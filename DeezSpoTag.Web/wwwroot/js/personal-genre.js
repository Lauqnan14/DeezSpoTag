(() => {
    'use strict';

    const apiBase = '/api/personal-genre';
    // Associations are lists of values, not one value per term. Only Status and
    // Era are single; the rest stay open so several can be picked in a row.
    const MULTIPLE_RESEARCH = new Set(['labels', 'regionTokens', 'places', 'countries']);
    const state = {
        // Style Construction owns every interpretation decision. The old mapping
        // and rule cards were folded into this one list, served by /decisions.
        taxonomy: [], settings: null, decisions: [],
        // Region is presentation state only. It is never sent to the resolver and it
        // never changes a classification; it only decides which slice of the one
        // taxonomy this table is currently showing.
        region: 'global',
        continent: 'global',
        browseContinents: new Map(),
        regionNames: {},
        country: '',
        countries: [],
        // Closed lists the row editors select from. Fetched with research when
        // edit mode opens; typing only filters these, it never adds a value.
        options: null,
        pickerOptionHtml: {},
        compositeProposals: [],
        // Independent outcomes for the components of a split review, keyed by
        // signature, component index and normalized raw value.
        splitDecisions: {},
        splitMapQueries: {},
        splitMapOpen: {},
        // Set while the shared Add/Update Taxonomy editor is open from a review.
        reviewEditor: null,
        // Explicit taxonomy normalization is a transient review, never a
        // persisted proposal. The source element restores focus on close.
        taxonomyNormalizationReview: null,
        taxonomyNormalizationBusy: false,
        taxonomyNormalizationSource: null,
        // Which already-saved normalization rule is being edited inline.
        savedRuleEdit: null,
        // Normalized Tags starts collapsed in browse mode; edit mode and
        // active search/filters always expand it (see the renderer).
        normalizedTagsExpanded: false,
        // Table state is owned by the table so loading, empty, filtered-empty and
        // error are all real states of the vocabulary surface rather than a single
        // message above it.
        taxonomyLoading: false,
        taxonomyError: null
    };
    const byId = id => document.getElementById(id);

    document.addEventListener('DOMContentLoaded', () => {
        bindMaintenance();
        bindRegions();
        bindRegionMapLoading();
        bindTaxonomy();
        bindTaxonomyControls();
        bindDecisions();
        bindPortability();
        bindVocabularyEdit();
        bindVocabularyMerge();
        bindSplitReview();
        void loadAll();
    });

    async function loadAll() {
        setStatus('Loading Personal Genre…');
        state.taxonomyLoading = true;
        renderTaxonomyLoading();
        const includeResearch = isVocabularyEditing();
        try {
            const results = await Promise.all([
                requestJson(taxonomyUrl(includeResearch)),
                requestJson(apiBase + '/settings'),
                requestJson(apiBase + '/decisions')
            ]);
            const taxonomy = results[0];
            state.taxonomyLoading = false;
            state.taxonomyError = null;
            state.taxonomy = Array.isArray(taxonomy && taxonomy.taxa) ? taxonomy.taxa : [];
            // The region vocabulary comes from the same response as the taxonomy, so
            // the names are never written out a second time on the client.
            readRegionDirectory(taxonomy && taxonomy.regions);
            readBrowseContinents(taxonomy && taxonomy.browseContinents);
            readCountryDirectory(taxonomy && taxonomy.countries);
            state.researchLoaded = includeResearch;
            state.settings = results[1] || {};
            state.decisions = Array.isArray(results[2]) ? results[2] : [];
            renderSettings();
            void loadCompositeProposals();
            renderTaxonomy();
            if (isVocabularyEditing() && !includeResearch) {
                ensureResearch().then(() => renderTaxonomy()).catch(error => setStatus(error.message, 'error'));
            }
            // The table is on screen first. The decision target picker is filled
            // after that paint so 4,000 options do not block the vocabulary.
            scheduleTaxonSelects();
            renderDecisions();
            // An outstanding data-integrity warning must survive a successful
            // load. Clear the status only when this response established that
            // there is nothing unreadable left to report.
            if (!(state.settings?.dataIssues || []).length) setStatus('');
        } catch (error) {
            console.error('Personal Genre load failed.', error);
            state.taxonomyLoading = false;
            // Only the vocabulary owns the table's error state. A failure in a
            // later panel must not hide terms that were already rendered.
            if (!state.taxonomy.length) {
                state.taxonomyError = error.message || 'Failed to load Personal Genre.';
                renderTaxonomy();
            }
            setStatus(error.message || 'Failed to load Personal Genre.', 'error');
        }
    }

    function bindMaintenance() {
        byId('pgRebuildButton')?.addEventListener('click', () => {
            void rebuildExistingResults();
        });

        // Vocabulary, writing rules and blocked genres share one section and one
        // save action. The legacy alias toggle is retired; profile runtime owns
        // enable, preserve, include and the retired genre limit.

        byId('pgTaxonKind')?.addEventListener('change', syncParentFieldVisibility);
        bindTokenAutocomplete('pgTaxonParents', 'parents');
        bindTokenAutocomplete('pgTaxonAliases', 'aliases');
        syncParentFieldVisibility();

        byId('pgTaxonomyTable')?.addEventListener('click', async event => {
            const savedEdit = event.target.closest?.('[data-pg-saved-edit]');
            const savedToggle = event.target.closest?.('[data-pg-saved-toggle]');
            const savedDelete = event.target.closest?.('[data-pg-saved-delete]');
            const savedSave = event.target.closest?.('[data-pg-saved-save]');
            const savedCancel = event.target.closest?.('[data-pg-saved-cancel]');
            const savedButton = savedEdit || savedToggle || savedDelete || savedSave || savedCancel;
            if (savedButton) {
                event.preventDefault();
                const action = savedEdit ? 'edit' : (savedToggle ? 'toggle'
                    : (savedDelete ? 'delete' : (savedSave ? 'save' : 'cancel')));
                const rawId = savedEdit?.dataset.pgSavedEdit
                    || savedToggle?.dataset.pgSavedToggle
                    || savedDelete?.dataset.pgSavedDelete
                    || savedSave?.dataset.pgSavedSave
                    || savedCancel?.dataset.pgSavedCancel;
                await manageSavedRule(action, rawId, savedSave?.closest('tr'));
                return;
            }
            const trigger = event.target.closest?.('[data-pg-proposal-action]');
            if (!trigger) return;
            const action = trigger.dataset.pgProposalAction;
            const signature = trigger.dataset.pgProposalSignature;
            const target = action === 'map'
                ? (trigger.parentElement?.querySelector?.('[data-pg-proposal-target]')?.value || '')
                : '';
            const allowed = ['accept', 'keep', 'ignore', 'add-genre', 'add-style', 'add-mood', 'add-both', 'map', 'block'];
            if (!allowed.includes(action) || !signature) return;
            if (action === 'map' && !target) {
                setStatus('Choose an existing Genre, Style or Mood to map this term to.', 'error');
                return;
            }
            try {
                const body = {
                    signature: signature,
                    kind: trigger.dataset.pgProposalKind || 'combined',
                    targetTaxonId: target || null,
                    expectedRevision: state.settings?.revision ?? null
                };
                await requestJson(apiBase + '/composite-proposals/' + action, {
                    method: 'POST',
                    body: JSON.stringify(body)
                });
                state.settings = await requestJson(apiBase + '/settings');
                renderSettings();
                await reloadTaxonomy();
                await loadCompositeProposals();
                const messages = {
                    accept: 'Combined tag approved for splitting.',
                    keep: 'Combined tag will stay as one value.',
                    ignore: 'Review item ignored.',
                    'add-genre': 'Added as a Genre.',
                    'add-style': 'Added as a Style.',
                    'add-mood': 'Added as a Mood.',
                    'add-both': 'Saved as both a Style and a Mood.',
                    map: 'Mapped to an existing term.',
                    block: 'Term added to the blocklist.'
                };
                setStatus(messages[action] || 'Decision saved.', 'success');
            } catch (error) {
                setStatus(error.message, 'error');
            }
        });
    }

    /// Builds the settings payload this tab still owns.
    ///
    /// Do not echo hidden compatibility preferences or full rule lists. A
    /// vocabulary save must not enable legacy automatic splitting, clear an
    /// untouched block list, or undo a newer rule from another browser tab.
    function collectSettings() {
        const blocked = byId('pgGenreBlockList')?.value;
        const savedBlockList = state.settings?.genreTagBlockList || [];
        const separators = [...(byId('pgSplitSeparators')?.querySelectorAll?.(
            '[data-pg-split-sep]:checked') || [])].map(input => input.dataset.pgSplitSep);
        const savedSeparators = state.settings?.compositeSeparators || ['/', '\\', '&'];
        const overlap = byId('pgMoodStyleOverlap')?.value;
        const savedOverlap = state.settings?.moodStyleOverlapBehavior === 'both' ? 'both' : 'review';
        return {
            ...(blocked !== undefined && blocked !== savedBlockList.join('\n')
                ? { genreTagBlockList: collectBlockList() } : {}),
            ...(separators.join('') !== savedSeparators.join('') ? { compositeSeparators: separators } : {}),
            ...(overlap && overlap !== savedOverlap ? { moodStyleOverlapBehavior: overlap } : {}),
            advancedCompositeNormalization: byId('pgAdvancedCompositeNormalization')?.checked === true,
        };
    }

    function collectBlockList() {
        const raw = byId('pgGenreBlockList')?.value || '';
        const saved = new Set(state.settings?.genreTagBlockList || []);
        return [...new Set(raw.split(/\r?\n/)
            .flatMap(line => saved.has(line.trim()) ? [line.trim()] : line.split(',').map(value => value.trim()))
            .filter(Boolean))];
    }

    async function saveSettings(payload) {
        state.settings = await requestJson(apiBase + '/settings', {
            method: 'POST',
            body: JSON.stringify({ ...payload, expectedRevision: state.settings?.revision || null })
        });
        if (state.settings) renderSettings({ preserveDrafts: true });
        return state.settings;
    }

    async function rebuildExistingResults() {
        const button = byId('pgRebuildButton');
        const status = byId('pgRebuildStatus');
        if (!button || button.disabled) return;

        button.disabled = true;
        const originalText = button.textContent;
        let afterTrackId = 0;
        let processed = 0;
        let resolved = 0;
        let skipped = 0;

        try {
            do {
                const result = await requestJson(
                    apiBase + '/rebuild?afterTrackId=' + encodeURIComponent(afterTrackId) + '&batchSize=200',
                    { method: 'POST' });

                const batchProcessed = Number(result?.processed || 0);
                processed += batchProcessed;
                resolved += Number(result?.resolved || 0);
                skipped += Number(result?.skipped || 0);
                afterTrackId = Number(result?.lastTrackId || afterTrackId);

                if (status) {
                    status.textContent =
                        'Rebuild running · ' + processed + ' processed · ' +
                        resolved + ' resolved · ' + skipped + ' skipped';
                }

                if (!result?.hasMore || batchProcessed === 0) {
                    break;
                }
            } while (true);

            if (status) {
                status.textContent =
                    'Rebuild complete · ' + processed + ' processed · ' +
                    resolved + ' resolved · ' + skipped + ' skipped. No audio analysis or file writes were performed.';
            }
            setStatus('Personal Genre rebuild complete.', 'success');
        } catch (error) {
            if (status) {
                status.textContent = 'Rebuild stopped: ' + (error.message || error);
            }
            setStatus(error.message || 'Personal Genre rebuild failed.', 'error');
        } finally {
            button.disabled = false;
            button.textContent = originalText;
        }
    }

    function renderSettings({ preserveDrafts = false } = {}) {
        const settings = state.settings || {};
        if (byId('pgAdvancedCompositeNormalization')) {
            byId('pgAdvancedCompositeNormalization').checked = settings.advancedCompositeNormalization === true;
        }
        if (byId('pgAutoSplitKnownTags')) {
            byId('pgAutoSplitKnownTags').checked = settings.autoSplitKnownTags === true;
        }
        if (byId('pgMoodStyleOverlap')) {
            byId('pgMoodStyleOverlap').value = settings.moodStyleOverlapBehavior === 'both' ? 'both' : 'review';
        }
        if (!preserveDrafts) {
            state.termEdits = Array.isArray(settings.termEdits) ? settings.termEdits : [];
            state.spellingConventions = Array.isArray(settings.spellingConventions) ? settings.spellingConventions : [];
        }
        if (byId('pgGenreBlockList')) {
            byId('pgGenreBlockList').value = (settings.genreTagBlockList || []).join('\n');
        }
        const selectedSeparators = settings.compositeSeparators || ['/', '\\', '&'];
        (byId('pgSplitSeparators')?.querySelectorAll?.('[data-pg-split-sep]') || [])
            .forEach(input => {
                input.checked = selectedSeparators.includes(input.dataset.pgSplitSep);
            });
        if ((settings.dataIssues || []).length) {
            setStatus(settings.dataIssuesRecovered
                ? 'Some stored preferences could not be read; last known values are in use.'
                : 'Some stored preferences could not be read; shipped defaults are in use until they are repaired.',
                'error');
        }
        void ensureVocabularyOptions().catch(() => {});
    }

    async function loadCompositeProposals() {
        try {
            const payload = await requestJson(apiBase + '/composite-proposals?status=pending');
            state.compositeProposals = Array.isArray(payload) ? payload : [];
        } catch {
            state.compositeProposals = [];
        }
        pruneReviewDecisions();
        renderCompositeReview();
    }

    function originalNameForValue(value) {
        const key = String(value || '').toLowerCase().replace(/[^0-9a-z]/g, '');
        const taxon = state.taxonomy.find(item =>
            [item.id, item.name].concat(item.aliases || [])
                .some(candidate => String(candidate || '').toLowerCase().replace(/[^0-9a-z]/g, '') === key));
        return taxon?.name || value;
    }

    function savedRuleCollections() {
        const settings = state.settings || {};
        // customGenreTagAliasRules is a read-only projection. The writable
        // collection is genreTagAliasRules; it is the one the API binds.
        return {
            split: settings.splitRules || [],
            consolidation: settings.consolidations || [],
            alias: settings.genreTagAliasRules || []
        };
    }

    function savedRuleCollectionName(kind) {
        if (kind === 'alias') return 'genreTagAliasRules';
        return kind === 'split' ? 'splitRules' : 'consolidations';
    }

    function isPersonalAliasRule(rule) {
        return (state.settings?.customGenreTagAliasRules || []).some(candidate =>
            spellingKey(candidate.alias) === spellingKey(rule.alias)
            && spellingKey(candidate.canonical) === spellingKey(rule.canonical));
    }

    function savedRuleId(item) {
        return item.kind + ':' + item.index;
    }

    function savedRuleEditRow(item, columns) {
        const textInput = (field, value) =>
            '<input type="text" data-pg-saved-field="' + field + '" value="' + escapeAttribute(value || '') + '" />';
        const checkInput = (field, checked) =>
            '<input type="checkbox" data-pg-saved-field="' + field + '"' + (checked ? ' checked' : '') + ' />';
        let fields;
        if (item.kind === 'split') {
            fields = textInput('sourceValue', item.sourceValue)
                + textInput('parts', (item.rule.parts || []).join(','))
                + checkInput('keepCombined', item.rule.keepCombined === true);
        } else if (item.kind === 'consolidation') {
            fields = textInput('sourceValue', item.sourceValue)
                + textInput('targetTaxonId', item.rule.targetTaxonId)
                + textInput('writtenSpelling', item.rule.writtenSpelling)
                + checkInput('preserveWrittenSpelling', item.rule.preserveWrittenSpelling === true);
        } else {
            fields = textInput('alias', item.rule.alias)
                + textInput('canonical', item.rule.canonical)
                + checkInput('enabled', item.rule.enabled !== false);
        }
        return '<tr class="gi-review-row gi-saved-edit-row"><td colspan="' + columns + '">' + fields +
            '<div class="genre-intelligence-row-actions">' +
            '<button class="action-btn action-btn-sm gi-btn--primary" type="button" data-pg-saved-save="' +
                escapeAttribute(savedRuleId(item)) + '">Save</button>' +
            '<button class="action-btn action-btn-sm gi-btn--ghost" type="button" data-pg-saved-cancel="' +
                escapeAttribute(savedRuleId(item)) + '">Cancel</button>' +
            '</div></td></tr>';
    }

    /// Applies an action to an already-saved preference through the settings
    /// replacement endpoint. There is no second rules system: the same list the
    /// API already owns is written back with one entry changed.
    async function manageSavedRule(action, rawId, row) {
        const [kind, indexText] = String(rawId || '').split(':');
        const index = Number.parseInt(indexText, 10);

        // Cancel is a UI-only action: it must work from the rendered button even
        // when the draft no longer matches a stored rule.
        if (action === 'cancel') {
            state.savedRuleEdit = null;
            renderCompositeReview();
            return;
        }
        const collection = savedRuleCollections()[kind];
        if (!collection || !Number.isInteger(index) || !collection[index]) return;
        const rule = collection[index];

        if (action === 'edit') {
            state.savedRuleEdit = { kind, index };
            renderCompositeReview();
            return;
        }

        const rules = collection.map(item => ({ ...item }));
        if (action === 'delete') {
            rules.splice(index, 1);
        } else if (action === 'toggle') {
            rules[index] = { ...rule, enabled: rule.enabled === false };
        } else if (action === 'save') {
            const value = field => row?.querySelector?.('[data-pg-saved-field="' + field + '"]');
            const checked = field => value(field)?.checked === true;
            const text = field => String(value(field)?.value ?? '').trim();
            if (kind === 'split') {
                rules[index] = {
                    ...rule,
                    sourceValue: text('sourceValue'),
                    parts: text('parts').split(',').map(part => part.trim()).filter(Boolean),
                    keepCombined: checked('keepCombined')
                };
            } else if (kind === 'consolidation') {
                rules[index] = {
                    ...rule,
                    sourceValue: text('sourceValue'),
                    targetTaxonId: text('targetTaxonId'),
                    writtenSpelling: text('writtenSpelling'),
                    preserveWrittenSpelling: checked('preserveWrittenSpelling')
                };
            } else {
                rules[index] = {
                    ...rule,
                    alias: text('alias'),
                    canonical: text('canonical'),
                    enabled: checked('enabled')
                };
            }
        } else {
            return;
        }

        try {
            await saveSettings({ [savedRuleCollectionName(kind)]: rules });
        } catch (error) {
            // A rejected save must not leave the row claiming success.
            setStatus(error.message || 'The preference could not be saved.', 'error');
            return;
        }
        state.savedRuleEdit = null;
        await reloadTaxonomy();
        await loadCompositeProposals();
        setStatus('Normalized Tags preference updated.', 'success');
    }

    function renderSavedNormalizationPreferences() {
        const settings = state.settings || {};
        const aliasRules = settings.genreTagAliasRules || [];
        const preferences = [
            ...(settings.splitRules || []).map((rule, index) => ({
                kind: 'split', index, rule,
                sourceValue: rule.sourceValue, targets: rule.keepCombined ? [rule.sourceValue] : rule.parts || [],
                operation: rule.keepCombined ? 'Keep combined' : 'Split', enabled: rule.enabled !== false
            })),
            ...(settings.consolidations || []).map((rule, index) => ({
                kind: 'consolidation', index, rule,
                sourceValue: rule.sourceValue,
                targets: [rule.preserveWrittenSpelling ? rule.writtenSpelling : originalNameForValue(rule.targetTaxonId)],
                identities: [rule.targetTaxonId],
                operation: 'Normalize', enabled: rule.enabled !== false
            })),
            ...aliasRules
                .map((rule, index) => ({ rule, index }))
                .filter(item => settings.normalizeGenreTags === true || isPersonalAliasRule(item.rule))
                .filter(item => item.rule.enabled === false || !state.taxonomy.some(taxon => taxon.name === item.rule.canonical
                    && [taxon.id, taxon.name].concat(taxon.aliases || []).some(value => spellingKey(value) === spellingKey(item.rule.alias))))
                .map(item => ({
                    kind: 'alias', index: item.index, rule: item.rule,
                    sourceValue: item.rule.alias, targets: [item.rule.canonical],
                    operation: 'Normalize',
                    enabled: settings.normalizeGenreTags === true && item.rule.enabled !== false
                }))
        ];
        const query = (byId('pgTaxonomySearch')?.value || '').trim().toLowerCase();
        const queryKey = spellingKey(query);
        const origin = (byId('pgTaxonomyOriginFilter')?.value || '').trim().toLowerCase();
        const kind = (byId('pgTaxonomyKindFilter')?.value || '').trim().toLowerCase();
        const filtered = preferences.filter(item => {
            if (!item.sourceValue || (origin && origin !== 'custom')) return false;
            const targets = (item.identities || item.targets).map(value => state.taxonomy.find(taxon =>
                [taxon.id, taxon.name].concat(taxon.aliases || []).some(candidate => spellingKey(candidate) === spellingKey(value))));
            if (kind && !targets.some(taxon => String(taxon?.kind || '').toLowerCase() === kind)) return false;
            if ((state.country || !['global', 'all'].includes(state.region)) && !targets.some(taxon => taxon && matchesRegion(taxon))) return false;
            const values = [item.sourceValue, item.operation].concat(item.targets);
            return !query || values.join(' ').toLowerCase().includes(query)
                || (queryKey && values.some(value => spellingKey(value).includes(queryKey)));
        });
        if (!filtered.length) return '';
        const editing = byId('personalGenrePage')?.classList.contains('pg-editing') === true;
        const columns = editing ? 9 : 6;
        // Collapsed by default in browse mode. Edit mode always expands it,
        // and any active search/filter that matches (filtered is non-empty
        // here) expands it too so results are never hidden.
        const filtersActive = query.length > 0 || kind.length > 0 || origin.length > 0
            || !!state.country || !['global', 'all'].includes(state.region || 'global');
        const normalizedExpanded = editing || filtersActive || state.normalizedTagsExpanded === true;
        const normalizedHeading = editing
            ? '<div class="download-section gi-normalized-tags-details"><span class="download-section-title mb-0">Normalized Tags</span></div>'
            : '<details class="download-section gi-normalized-tags-details"' + (normalizedExpanded ? ' open' : '') + '>' +
                '<summary class="download-section-title mb-0">Normalized Tags</summary></details>';
        return '<tr class="gi-review-heading gi-normalized-heading"><td colspan="' + columns + '">' + normalizedHeading + '</td></tr>' +
            filtered.map(item => {
                const id = escapeAttribute(savedRuleId(item));
                const actions = editing
                    ? '<div class="genre-intelligence-row-actions">' +
                        '<button class="action-btn action-btn-sm" type="button" data-pg-saved-edit="' + id + '">Edit</button>' +
                        '<button class="action-btn action-btn-sm" type="button" data-pg-saved-toggle="' + id + '">' +
                            (item.enabled ? 'Disable' : 'Enable') + '</button>' +
                        '<button class="action-btn action-btn-sm gi-btn--ghost" type="button" data-pg-saved-delete="' + id + '">Delete</button>' +
                        '</div>'
                    : '';
                const editRow = editing && state.savedRuleEdit
                    && state.savedRuleEdit.kind === item.kind && state.savedRuleEdit.index === item.index
                    ? savedRuleEditRow(item, columns)
                    : '';
                // Column discipline: Original name holds only the names written
                // to files (the rule's targets); the found composite/source
                // name belongs in Aliases, exactly as on a taxonomy row.
                const kindBadges = item.targets.map(value => {
                    const taxon = (state.taxonomy || []).find(candidate =>
                        candidate.id === value
                        || [candidate.id, candidate.name].concat(candidate.aliases || [])
                            .some(candidateValue => spellingKey(candidateValue) === spellingKey(value)));
                    return taxon
                        ? '<span class="genre-intelligence-badge genre-intelligence-badge-kind">' + escapeHtml(taxon.kind) + '</span>'
                        : '';
                }).filter(Boolean).join(' ') || '<span class="gi-dash">—</span>';
                return '<tr class="gi-review-row' + (normalizedExpanded ? '' : ' gi-normalized-collapsed') + '" data-pg-saved-row="' + id + '">' +
                    '<td class="genre-intelligence-edit-only"></td>' +
                    '<td>' +
                    item.targets.map(value => '<span class="pg-token-chip">' + escapeHtml(value) + '</span>').join(' ') +
                    '<span class="gi-term-id">' + escapeHtml(item.operation) + ' · ' + (item.enabled ? 'Enabled' : 'Disabled') + '</span>' +
                    '</td><td>' + kindBadges + '</td>' +
                    '<td><span class="gi-dash">—</span></td>' +
                    '<td><span class="pg-token-chip">' + escapeHtml(item.sourceValue) + '</span></td>' +
                    '<td><span class="gi-dash">—</span></td>' +
                    '<td><span class="genre-intelligence-badge genre-intelligence-badge-custom">Custom</span></td>' +
                    '<td class="genre-intelligence-edit-only"><span class="gi-dash">—</span></td>' +
                    '<td class="genre-intelligence-edit-only">' + actions + '</td></tr>' + editRow;
            }).join('');
    }

    /// Pending combined values are rows at the top of the same vocabulary table.
    /// They stay proposals until the user explicitly approves, keeps or ignores
    /// them, and the amber block follows the visible columns in both modes.
    function renderCompositeReview() {
        const body = byId('pgCompositeReviewBody');
        if (!body) return;
        const saved = renderSavedNormalizationPreferences();
        const editing = byId('personalGenrePage')?.classList.contains('pg-editing') === true;
        const columns = editing ? 9 : 6;
        // Unknown detection is independent of the combined-value setting.
        const items = state.compositeProposals || [];
        if (!items.length) {
            body.innerHTML = saved;
            renderTaxonNormalizationReview();
            return;
        }

        const heading = items.length
            ? '<tr class="gi-review-heading"><td colspan="' + columns + '">' +
                'Flagged Tags <small>' + items.length + ' value' +
                (items.length === 1 ? '' : 's') + ' observed · nothing applied yet</small></td></tr>'
            : '';
        const rows = items.map(item => {
            if (editing && item.splitSuggested && typeof renderSplitReview === 'function') {
                return renderSplitReview(item, columns);
            }
            const isUnknown = item.kind === 'unknown';
            const sources = (item.sourceValues || [item.rawValue])
                .filter((value, index, array) => value && array.findIndex(other =>
                    String(other).toLowerCase() === String(value).toLowerCase()) === index);
            const variants = sources.filter(value => String(value).toLowerCase() !== String(item.rawValue).toLowerCase()).map(displaySpelling);
            const parts = (item.parts || []).map(originalNameForValue).map(displaySpelling).map(part =>
                '<span class="pg-token-chip">' + escapeHtml(part) + '</span>').join('');
            const aliases = variants.length
                ? '<div class="pg-token-chips">' + variants.map(value =>
                    '<span class="pg-token-chip">' + escapeHtml(value) + '</span>').join('') + '</div>'
                : '<span class="gi-dash">—</span>';
            const fields = (item.fields || []).map(field => escapeHtml(String(field))).join(', ') || 'Genre/Style';
            // Browse puts the actual kind (the field the value was seen in) in
            // the dedicated Kind column and carries no Unknown/Combined badge.
            // The edit row below is unchanged: it keeps its status badge and
            // the seen-count/field subline exactly as before.
            const kindCell = editing
                ? '<span class="genre-intelligence-badge genre-intelligence-badge-pending">' +
                    (isUnknown ? 'Unknown' : 'Combined') + '</span>'
                : (item.fields || []).length
                    ? (item.fields || []).map(field =>
                        '<span class="genre-intelligence-badge genre-intelligence-badge-kind">' + escapeHtml(String(field)) + '</span>').join(' ')
                    : '<span class="gi-dash">—</span>';
            const seenLine = 'seen ' + escapeHtml(String(item.occurrences || 1)) + ' time' +
                ((item.occurrences || 1) === 1 ? '' : 's') + (editing ? ' · ' + fields : '');
            const base = escapeAttribute(item.signature) + '" data-pg-proposal-kind="' +
                (isUnknown ? 'unknown' : 'combined');
            const button = (action, label, primary) =>
                '<button class="action-btn action-btn-sm' + (primary ? ' gi-btn--primary' : '') +
                '" type="button" data-pg-proposal-action="' + action +
                '" data-pg-proposal-signature="' + base + '">' + label + '</button>';
            // An auto-split remainder (an unknown piece left after its known
            // pieces moved to Genre Normalization) can only be added as a
            // Genre/Style, mapped to an existing term, or blocked — no Ignore.
            const isAutoSplitRemainder = isUnknown
                && (item.componentDecisions || []).some(decision => decision.action === 'preserve');
            const actions = isUnknown
                ? button('add-genre', 'Add as Genre', true) + button('add-style', 'Add as Style') +
                    button('add-mood', 'Add as Mood') + button('add-both', 'Add as Both') +
                    renderPicker({ key: 'proposal-target', optionKey: 'proposal-target',
                        proposal: true, label: 'Genres, Styles and Moods' }) +
                    button('map', 'Map to existing') +
                    (isAutoSplitRemainder ? '' : button('ignore', 'Ignore', false)) + button('block', 'Block')
                : button('accept', 'Approve split', true) + button('keep', 'Keep combined') +
                    button('ignore', 'Ignore') + button('block', 'Block');
            return '<tr class="gi-review-row">' +
                '<td class="genre-intelligence-edit-only"></td>' +
                '<td><span class="gi-term-name">' + escapeHtml(item.rawValue) + '</span>' +
                    '<span class="gi-term-id">' + seenLine + '</span></td>' +
                '<td>' + kindCell + '</td>' +
                '<td><div class="pg-token-chips">' + parts + '</div></td>' +
                '<td>' + aliases + '</td>' +
                '<td><span class="gi-dash">—</span></td>' +
                '<td><span class="genre-intelligence-badge genre-intelligence-badge-neutral">Detected</span></td>' +
                '<td class="genre-intelligence-edit-only"><span class="genre-intelligence-badge genre-intelligence-badge-pending">Pending</span></td>' +
                '<td class="genre-intelligence-edit-only"><div class="genre-intelligence-row-actions">' +
                    actions + '</div></td></tr>';
        }).join('');
        body.innerHTML = heading + rows + saved;
        renderTaxonNormalizationReview();
        if (typeof applySplitMapFilters === 'function') applySplitMapFilters();
    }

    // ---------- Split review: one independent decision per component ----------

    function splitKey(signature, index, raw) {
        return signature + '|' + index + '|' + spellingKey(raw);
    }

    function decisionForComponent(item, component, index) {
        const key = splitKey(item.signature, index, component.raw);
        // A blocklisted component is decided as blocked by default, even when it
        // also resolves in the taxonomy: the blocklist filters it at write time.
        return state.splitDecisions[key]
            || (component.blocked ? { action: 'block' }
                : (component.resolved ? { action: 'identity' } : null));
    }

    function setComponentDecision(item, component, index, decision) {
        const key = splitKey(item.signature, index, component.raw);
        if (decision) state.splitDecisions[key] = decision;
        else delete state.splitDecisions[key];
        delete state.splitMapOpen[key];
        renderCompositeReview();
    }

    function componentOutcome(item, component, index) {
        const decision = decisionForComponent(item, component, index);
        if (!decision) return { name: null, kind: null, action: 'unresolved' };
        if (decision.action === 'block') return { name: null, kind: null, action: 'block' };
        if (decision.action === 'identity') {
            return { name: component.name, kind: component.kind, action: 'identity' };
        }
        if (decision.action === 'map') {
            const target = (state.taxonomy || []).find(taxon => taxon.id === decision.targetTaxonId);
            return {
                name: target?.name || decision.targetName,
                kind: target?.kind || decision.targetKind,
                action: 'map'
            };
        }
        return { name: decision.name, kind: decision.kind, action: 'add' };
    }

    function splitPreview(item, components) {
        const result = { genres: [], styles: [], blocked: [], unresolved: [] };
        components.forEach((component, index) => {
            const outcome = componentOutcome(item, component, index);
            if (outcome.action === 'unresolved') { result.unresolved.push(component.raw); return; }
            if (outcome.action === 'block') { result.blocked.push(component.raw); return; }
            const kind = String(outcome.kind || '').toLowerCase() === 'style' ? 'styles' : 'genres';
            result[kind].push(outcome.name || component.raw);
        });
        return result;
    }

    function mapPanelHtml(key) {
        const query = state.splitMapQueries[key] || '';
        return '<div class="pg-split-map" data-pg-split-map="' + escapeAttribute(key) + '">' +
            '<input type="search" class="pg-split-map-search" value="' + escapeAttribute(query) +
            '" placeholder="Search genres and styles…" aria-label="Search genres and styles" />' +
            '<div class="pg-split-map-options">' +
            pickerOptionHtml('split-map-' + key, 'proposal-target') + '</div>' +
            '<div class="pg-split-map-count helper"></div></div>';
    }

    function applySplitMapFilters() {
        ['pgCompositeReviewBody', 'pgTaxonNormalizeReviewBody'].flatMap(id =>
            [...(byId(id)?.querySelectorAll?.('.pg-split-map') || [])]).forEach(panel => {
            const query = (state.splitMapQueries[panel.dataset.pgSplitMap] || '').trim().toLowerCase();
            let shown = 0;
            const options = panel.querySelectorAll('.pg-picker-option');
            options.forEach(option => {
                const visible = !query || String(option.textContent || '').toLowerCase().includes(query);
                option.hidden = !visible;
                if (visible) shown++;
            });
            const count = panel.querySelector('.pg-split-map-count');
            if (count) {
                count.textContent = 'Showing ' + shown + ' of ' + options.length + ' terms · scroll to choose';
            }
        });
    }

    function splitChips(values, kind) {
        return values.length
            ? '<span class="pg-token-chips">' + values.map(value =>
                '<span class="pg-token-chip pg-split-chip pg-split-chip--' + kind + '">' +
                escapeHtml(value) + '</span>').join('') + '</span>'
            : '<span class="gi-dash">—</span>';
    }

    function renderSplitReview(item, columns) {
        const components = Array.isArray(item.components) ? item.components : [];
        if (!item.splitSuggested || components.length < 2) return '';
        const preview = splitPreview(item, components);
        const decided = components.filter((component, index) =>
            decisionForComponent(item, component, index)).length;
        const cards = components.map((component, index) => {
            const key = splitKey(item.signature, index, component.raw);
            const decision = decisionForComponent(item, component, index);
            const badge = !decision
                ? '<span class="genre-intelligence-badge genre-intelligence-badge-pending">Unresolved</span>'
                : decision.action === 'block'
                    ? '<span class="genre-intelligence-badge genre-intelligence-badge-neutral">Blocked</span>'
                    : '<span class="genre-intelligence-badge genre-intelligence-badge-custom">Decided</span>';
            const identity = component.resolved
                ? '<div class="pg-split-identity"><strong>' + escapeHtml(component.name || component.taxonId) +
                    '</strong> · ' + escapeHtml(component.kind || '') + ' · <code>' +
                    escapeHtml(component.taxonId || '') + '</code>' +
                    (component.matchedBy ? '<span class="helper">Matched by ' + escapeHtml(component.matchedBy) + '</span>' : '') +
                    '</div>'
                : '<div class="pg-split-identity pg-split-identity--muted">No taxonomy identity. Map it, add it or block it.</div>';
            const atomic = component.atomic
                ? '<div class="helper">Protected atomic name: its separator is part of the name.</div>' : '';
            const button = (action, label, pressed) =>
                '<button type="button" class="action-btn action-btn-sm' + (pressed ? ' gi-btn--primary' : '') +
                '" data-pg-split-action="' + action + '" data-pg-split-key="' + escapeAttribute(key) + '">' +
                label + '</button>';
            const actions =
                (component.resolved ? button('identity', 'Use identity', decision?.action === 'identity') : '') +
                button('map', decision?.action === 'map' ? 'Change mapping' : 'Map to existing', decision?.action === 'map') +
                button('add-genre', 'Add as Genre', decision?.action === 'add' && decision?.kind === 'genre') +
                button('add-style', 'Add as Style', decision?.action === 'add' && decision?.kind === 'style') +
                button('block', 'Block', decision?.action === 'block');
            return '<article class="pg-split-component">' +
                '<div class="pg-split-component__head"><span class="gi-term-name">' +
                escapeHtml(component.raw) + '</span>' + badge + '</div>' + atomic + identity +
                '<div class="pg-split-component__actions">' + actions + '</div>' +
                (state.splitMapOpen[key] ? mapPanelHtml(key) : '') + '</article>';
        }).join('');
        const blocked = preview.unresolved.length > 0;
        const status = blocked
            ? preview.unresolved.length + ' component' + (preview.unresolved.length === 1 ? '' : 's') +
                ' still need a decision: ' + preview.unresolved.join(', ') + '.'
            : 'All ' + components.length + ' components have an outcome.';
        return '<tr class="gi-split-review-row"><td colspan="' + columns + '">' +
            '<div class="pg-split-review" data-pg-split-signature="' + escapeAttribute(item.signature) + '">' +
            '<div class="pg-split-review__head"><strong class="gi-term-name">' + escapeHtml(item.rawValue) +
            '</strong><span class="genre-intelligence-badge genre-intelligence-badge-pending">' +
            (item.taxonomySource ? 'Normalize review' : 'Split review') + '</span>' +
            '<span class="helper">' + decided + ' of ' + components.length + ' components decided · nothing written yet</span></div>' +
            '<div class="pg-split-components">' + cards + '</div>' +
            '<div class="pg-split-preview">' +
            '<div><span class="download-section-title">Original value</span><span class="pg-token-chip">' +
            escapeHtml(item.rawValue) + '</span></div>' +
            '<div><span class="download-section-title">Resulting Genre values</span>' + splitChips(preview.genres, 'genre') + '</div>' +
            '<div><span class="download-section-title">Resulting Style values</span>' + splitChips(preview.styles, 'style') + '</div>' +
            '<div><span class="download-section-title">Blocked components</span>' + splitChips(preview.blocked, 'blocked') + '</div>' +
            '</div>' +
            '<div class="pg-split-approve"><span class="helper" role="status">' + escapeHtml(status) + '</span>' +
            (item.taxonomySource
                ? '<button type="button" class="action-btn action-btn-sm" data-pg-split-cancel="' +
                    escapeAttribute(item.signature) + '">Cancel</button>'
                : '') +
            '<button type="button" class="action-btn action-btn-sm gi-btn--primary" data-pg-split-approve="' +
            escapeAttribute(item.signature) + '"' + (blocked ? ' disabled="disabled"' : '') + '>' +
            (item.taxonomySource ? 'Approve normalization' : 'Approve split') + '</button>' +
            '</div></div></td></tr>';
    }

    function findSplitContext(key) {
        const parts = String(key || '').split('|');
        const transient = taxonomyReviewItem();
        const item = (state.compositeProposals || []).find(proposal => proposal.signature === parts[0])
            || (transient && transient.signature === parts[0] ? transient : null);
        const index = Number(parts[1]);
        const component = item?.components?.[index];
        return item && component ? { item, index, component } : null;
    }

    async function approveSplit(signature) {
        const active = state.taxonomyNormalizationReview;
        const taxonomyReview = active && signature === taxonomySignature(active.sourceTaxonId)
            ? active : null;
        // A double click must not send the same taxonomy approval twice.
        if (taxonomyReview && state.taxonomyNormalizationBusy) return;
        const item = taxonomyReview
            ? taxonomyReviewItem()
            : (state.compositeProposals || []).find(proposal => proposal.signature === signature);
        if (!item || !item.splitSuggested) return;
        const components = item.components || [];
        const unresolved = components.filter((component, index) =>
            !decisionForComponent(item, component, index));
        if (unresolved.length) {
            setStatus('Decide every component before approving: ' +
                unresolved.map(component => component.raw).join(', ') + '.', 'error');
            return;
        }
        const decisions = components.map((component, index) => {
            const decision = decisionForComponent(item, component, index);
            return {
                raw: component.raw,
                action: decision.action,
                targetTaxonId: decision.targetTaxonId || null,
                name: decision.name || null,
                kind: decision.kind || null,
                parentIds: decision.parentIds || null,
                aliases: decision.aliases || null,
                regions: decision.regions || null
            };
        });

        if (taxonomyReview) {
            // The transient signature is a UI key only. The approval carries the
            // saved taxon id and the revision the preview was computed from.
            if (hasDirtyVocabularyDrafts()) {
                setStatus('Save vocabulary edits before approving this normalization.', 'error');
                return;
            }
            state.taxonomyNormalizationBusy = true;
            const sourceTaxonId = taxonomyReview.sourceTaxonId;
            try {
                await requestJson(apiBase + '/composite-proposals/apply-split', {
                    method: 'POST',
                    body: JSON.stringify({
                        sourceTaxonId: sourceTaxonId,
                        expectedRevision: taxonomyReview.revision,
                        components: decisions
                    })
                });
                state.settings = await requestJson(apiBase + '/settings');
                renderSettings({ preserveDrafts: true });
                await reloadTaxonomy();
                await loadCompositeProposals();
                clearTaxonomyReviewDecisions(sourceTaxonId);
                state.taxonomyNormalizationReview = null;
                renderCompositeReview();
                restoreNormalizationFocus(sourceTaxonId);
                setStatus('Normalization approved. The saved split now applies to Genre and Style values.', 'success');
            } catch (error) {
                // Keep every choice and the review so the user can retry or cancel.
                setStatus(error.message || 'The normalization could not be saved.', 'error');
            } finally {
                state.taxonomyNormalizationBusy = false;
            }
            return;
        }

        try {
            await requestJson(apiBase + '/composite-proposals/apply-split', {
                method: 'POST',
                body: JSON.stringify({
                    signature: signature,
                    expectedRevision: state.settings?.revision || null,
                    components: decisions
                })
            });
            state.settings = await requestJson(apiBase + '/settings');
            renderSettings();
            await reloadTaxonomy();
            await loadCompositeProposals();
            setStatus('Split approved. The saved Genre, Style and blocked values now apply.', 'success');
        } catch (error) {
            setStatus(error.message, 'error');
        }
    }

    function openReviewEditor(signature, index, raw, kind) {
        const slugValue = String(raw || '').toLowerCase()
            .replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, '') || 'custom-term';
        byId('pgTaxonId').value = 'custom-' + slugValue;
        byId('pgTaxonId').readOnly = false;
        byId('pgTaxonName').value = raw || '';
        byId('pgTaxonKind').value = kind;
        byId('pgTaxonParents').value = '';
        byId('pgTaxonAliases').value = '';
        delete byId('pgTaxonForm')?.dataset.pgExistingTaxon;
        syncParentFieldVisibility();
        fillTaxonRegions([]);
        (byId('pgTaxonDetails')?.querySelectorAll?.('[data-pg-region-option]') || [])
            .forEach(option => { option.disabled = false; });
        const details = byId('pgTaxonDetails');
        if (details) details.open = true;
        const cancel = byId('pgReviewEditorCancel');
        if (cancel) cancel.hidden = false;
        state.reviewEditor = { signature: signature, index: index, raw: raw, kind: kind };
        byId('pgTaxonName')?.focus();
        details?.scrollIntoView?.({ block: 'start' });
    }

    function closeReviewEditor() {
        const details = byId('pgTaxonDetails');
        if (details) details.open = false;
        const cancel = byId('pgReviewEditorCancel');
        if (cancel) cancel.hidden = true;
        byId('pgCompositeReviewBody')?.scrollIntoView?.({ block: 'start' });
    }

    function bindSplitReview() {
        // The flagged-tag review and the explicit taxonomy review share these
        // handlers; only the host table differs.
        const reviewHosts = [byId('pgCompositeReviewBody'), byId('pgTaxonNormalizeReviewBody')]
            .filter(Boolean);
        const onSplitReviewClick = event => {
            if (!byId('personalGenrePage')?.classList.contains('pg-editing')) return;
            const option = event.target.closest?.('.pg-split-map-options [data-pg-option-value]');
            if (option) {
                event.preventDefault();
                event.stopPropagation();
                const key = option.closest('[data-pg-split-map]')?.dataset.pgSplitMap;
                const context = findSplitContext(key);
                if (!context) return;
                const target = pickerOptions('proposal-target')
                    .find(candidate => candidate.value === option.dataset.pgOptionValue);
                state.splitDecisions[key] = {
                    action: 'map',
                    targetTaxonId: option.dataset.pgOptionValue,
                    targetName: target?.label || option.textContent,
                    targetKind: target?.kind || 'Genre'
                };
                delete state.splitMapOpen[key];
                renderCompositeReview();
                return;
            }

            const button = event.target.closest?.('[data-pg-split-action]');
            if (button) {
                event.preventDefault();
                event.stopPropagation();
                const key = button.dataset.pgSplitKey;
                const context = findSplitContext(key);
                if (!context) return;
                const action = button.dataset.pgSplitAction;
                if (action === 'map') {
                    state.splitMapOpen[key] = state.splitMapOpen[key] !== true;
                    renderCompositeReview();
                    ['pgCompositeReviewBody', 'pgTaxonNormalizeReviewBody'].flatMap(id =>
                        [...(byId(id)?.querySelectorAll?.('[data-pg-split-map]') || [])]).forEach(panel => {
                        if (panel.dataset.pgSplitMap === key) {
                            panel.querySelector('.pg-split-map-search')?.focus();
                        }
                    });
                    return;
                }
                if (action === 'block') {
                    const current = decisionForComponent(context.item, context.component, context.index);
                    setComponentDecision(context.item, context.component, context.index,
                        current?.action === 'block'
                            ? (context.component.resolved ? { action: 'identity' } : null)
                            : { action: 'block' });
                    return;
                }
                if (action === 'identity') {
                    setComponentDecision(context.item, context.component, context.index, { action: 'identity' });
                    return;
                }
                if (action === 'add-genre' || action === 'add-style') {
                    openReviewEditor(context.item.signature, context.index, context.component.raw,
                        action === 'add-genre' ? 'genre' : 'style');
                }
                return;
            }

            const cancel = event.target.closest?.('[data-pg-split-cancel]');
            if (cancel) {
                event.preventDefault();
                event.stopPropagation();
                cancelTaxonNormalization();
                return;
            }

            const approve = event.target.closest?.('[data-pg-split-approve]');
            if (approve) {
                event.preventDefault();
                event.stopPropagation();
                void approveSplit(approve.dataset.pgSplitApprove);
            }
        };
        reviewHosts.forEach(host => host.addEventListener('click', onSplitReviewClick));

        const onSplitReviewInput = event => {
            if (!event.target.matches?.('.pg-split-map-search')) return;
            const panel = event.target.closest('[data-pg-split-map]');
            if (!panel) return;
            state.splitMapQueries[panel.dataset.pgSplitMap] = event.target.value;
            applySplitMapFilters();
        };
        reviewHosts.forEach(host => host.addEventListener('input', onSplitReviewInput));

        // The Mood/Style overlap choice is shared settings, saved through the
        // settings endpoint like the separators. Flagged overlaps depend on
        // it, so the pending list is re-read after a change.
        byId('pgMoodStyleOverlap')?.addEventListener('change', event => {
            const behavior = event.target.value === 'both' ? 'both' : 'review';
            void saveSettings({ moodStyleOverlapBehavior: behavior })
                .then(() => loadCompositeProposals())
                .catch(error => setStatus(error.message, 'error'));
        });

        // A separator change changes which values are offered for review, so the
        // pending list must be re-read from the server after the choice is saved.
        (byId('pgSplitSeparators')?.querySelectorAll?.('[data-pg-split-sep]') || [])
            .forEach(input => input.addEventListener('change', () => {
                const separators = [...(byId('pgSplitSeparators')?.querySelectorAll?.(
                    '[data-pg-split-sep]:checked') || [])]
                    .map(item => item.dataset.pgSplitSep);
                void saveSettings({ compositeSeparators: separators })
                    .then(() => loadCompositeProposals())
                    .catch(error => setStatus(error.message, 'error'));
            }));

        // The Auto-Split checkbox sits in the profile runtime row, whose other
        // toggles save with Save Preferences — but this shared learning
        // preference is stored by the settings endpoint, not the profile.
        // Save it on the toggle itself so no button choice can lose it; on
        // failure the checkbox reverts and the error is shown.
        function reviewRowSignature(row) {
            const split = row.querySelector?.('[data-pg-split-signature]');
            if (split?.dataset?.pgSplitSignature) return split.dataset.pgSplitSignature;
            const button = row.querySelector?.('[data-pg-proposal-signature]');
            return button?.dataset?.pgProposalSignature || null;
        }

        // Walks every flagged tag in order: each row is highlighted while the
        // server auto-splits that one tag, then settings and both lists are
        // re-read after EACH tag, so a moved tag appears under Genre
        // Normalization immediately and only unknown remainders stay flagged.
        async function runAutoSplitAnalysis() {
            const reducedMotion = typeof window !== 'undefined'
                && window.matchMedia?.('(prefers-reduced-motion: reduce)')?.matches === true;
            const pending = [...(state.compositeProposals || [])];
            for (const item of pending) {
                const signature = item.signature;
                const label = item.rawValue || signature;
                const row = document.querySelectorAll
                    ? [...document.querySelectorAll('#pgCompositeReviewBody tr.gi-review-row, #pgCompositeReviewBody tr.gi-split-review-row')]
                        .find(candidate => reviewRowSignature(candidate) === signature) || null
                    : null;
                row?.scrollIntoView?.({ block: 'center', behavior: reducedMotion ? 'auto' : 'smooth' });
                row?.classList.add('pg-autosplit-analyzing');
                setStatus('Analyzing ' + label + '…');
                try {
                    await requestJson(apiBase + '/composite-proposals/auto-split', {
                        method: 'POST',
                        body: JSON.stringify({ signature })
                    });
                } catch (error) {
                    setStatus(error.message || ('Analysis failed for ' + label + '.'), 'error');
                }
                row?.classList.remove('pg-autosplit-analyzing');
                state.settings = await requestJson(apiBase + '/settings');
                renderSettings({ preserveDrafts: true });
                await reloadTaxonomy();
                await loadCompositeProposals();
                if (!reducedMotion) await new Promise(resolve => setTimeout(resolve, 700));
            }
            setStatus('Auto-Split analysis complete.', 'success');
        }

        // Checking the box only stages the choice. The top Save Preferences
        // button persists it (like the other profile runtime toggles); only
        // then is Auto-Split enabled and the flagged tags analyzed.
        byId('autotag-save')?.addEventListener('click', async () => {
            const box = byId('pgAutoSplitKnownTags');
            if (!box) return;
            const enabled = box.checked === true;
            const wasEnabled = state.settings?.autoSplitKnownTags === true;
            if (enabled === wasEnabled) return;
            try {
                await saveSettings({ autoSplitKnownTags: enabled });
            } catch (error) {
                box.checked = wasEnabled;
                setStatus(error.message || 'Auto-Split Known Tags could not be saved.', 'error');
                return;
            }
            if (enabled) {
                try {
                    await runAutoSplitAnalysis();
                } catch (error) {
                    setStatus(error.message || 'Auto-Split analysis could not be completed.', 'error');
                }
            }
        });

        const onNormalizedToggle = event => {
            const details = event.target.closest?.('.gi-normalized-tags-details');
            if (!details || state.normalizedTagsExpanded === details.open) return;
            state.normalizedTagsExpanded = details.open === true;
            renderCompositeReview();
        };
        reviewHosts.forEach(host => host.addEventListener('toggle', onNormalizedToggle, true));

        byId('pgReviewEditorCancel')?.addEventListener('click', () => {
            if (!state.reviewEditor) {
                closeReviewEditor();
                return;
            }
            state.reviewEditor = null;
            closeReviewEditor();
            renderCompositeReview();
            setStatus('Addition canceled. That component is still unresolved.', 'success');
        });
    }

    // ---------- Explicit taxonomy normalization: transient, never a proposal ----------

    /// A taxonomy review reuses the flagged-tag review UI and its decision keys.
    /// Its signature is a UI key only; the approval sends the saved taxon id.
    function taxonomySignature(sourceTaxonId) {
        return 'taxonomy:' + sourceTaxonId;
    }

    function enabledCompositeSeparators() {
        return state.settings?.compositeSeparators || ['/', '\\', '&'];
    }

    /// The Normalize action is offered for the two kinds a split can write and
    /// only when the name contains a separator the settings currently enable.
    /// The server stays authoritative: it explains when no review can be built.
    function canNormalizeTaxon(item) {
        if (!item || !item.name) return false;
        const kind = String(item.kind || '').toLowerCase();
        if (kind !== 'genre' && kind !== 'style') return false;
        // R&B and its variants are single terms. The ampersand is part of the
        // name, never a separator to review.
        const name = String(item.name).trim().toLowerCase();
        if (name.includes('r&b') || name.includes('rhythm and blues') || name === 'rhythm & blues') return false;
        return enabledCompositeSeparators().some(separator => String(item.name).includes(separator));
    }

    function normalizeTaxonAction(item) {
        if (!canNormalizeTaxon(item)) return '';
        return '<button class="action-btn action-btn-sm" type="button" data-pg-normalize-taxon="' +
            escapeAttribute(item.id) + '">Normalize</button>';
    }

    function taxonomyReviewItem() {
        const active = state.taxonomyNormalizationReview;
        if (!active || !active.review) return null;
        return { ...active.review, signature: taxonomySignature(active.sourceTaxonId), taxonomySource: true };
    }

    /// The explicit review lives in the vocabulary editor, beside the term
    /// fields it normalizes, and reuses the flagged-tag review markup.
    function renderTaxonNormalizationReview() {
        const host = byId('pgTaxonNormalizeReviewBody');
        if (!host) return;
        const editing = byId('personalGenrePage')?.classList.contains('pg-editing') === true;
        const transient = editing ? taxonomyReviewItem() : null;
        host.innerHTML = transient ? renderSplitReview(transient, 9) : '';
    }

    /// A row edit is marked on the row until Save vocabulary sweeps it, and the
    /// shared editors hold their own open drafts. Opening or approving a review
    /// must not overwrite any of them through a reload or a render.
    function hasDirtyVocabularyDrafts() {
        if (state.reviewEditor || state.savedRuleEdit) return true;
        const dirtyRow = '[data-pg-taxon][data-pg-edited="true"]';
        return Boolean(document.querySelector?.('#pgTaxonomyBody ' + dirtyRow)
            || byId('pgTaxonomyBody')?.querySelector?.(dirtyRow));
    }

    function clearTaxonomyReviewDecisions(sourceTaxonId) {
        const signature = taxonomySignature(sourceTaxonId);
        [state.splitDecisions, state.splitMapOpen, state.splitMapQueries].forEach(collection => {
            Object.keys(collection || {}).forEach(key => {
                if (key.split('|')[0] === signature) delete collection[key];
            });
        });
    }

    /// Decisions survive a proposal reload while their review is active, and are
    /// dropped once it closes. They never touch another review's keys.
    function pruneReviewDecisions() {
        const pending = new Set((state.compositeProposals || []).map(item => item.signature));
        if (state.taxonomyNormalizationReview) {
            pending.add(taxonomySignature(state.taxonomyNormalizationReview.sourceTaxonId));
        }
        [state.splitDecisions, state.splitMapOpen].forEach(collection => {
            Object.keys(collection || {}).forEach(key => {
                if (!pending.has(key.split('|')[0])) delete collection[key];
            });
        });
    }

    /// The action button is re-created when the table re-renders, so a stored
    /// element that is no longer connected is replaced by the matching new one.
    function restoreNormalizationFocus(sourceTaxonId) {
        const source = state.taxonomyNormalizationSource;
        state.taxonomyNormalizationSource = null;
        if (source && source.isConnected !== false) {
            source.focus?.();
            return;
        }
        byId('pgTaxonomyBody')?.querySelector?.(
            '[data-pg-normalize-taxon="' + sourceTaxonId + '"]')?.focus?.();
    }

    async function openTaxonNormalization(taxonId, sourceElement) {
        if (!taxonId || state.taxonomyNormalizationBusy) return;
        if (hasDirtyVocabularyDrafts()) {
            setStatus('Save vocabulary edits before opening a normalization review.', 'error');
            return;
        }
        state.taxonomyNormalizationBusy = true;
        state.taxonomyNormalizationSource = sourceElement
            || byId('pgTaxonomyBody')?.querySelector?.('[data-pg-normalize-taxon="' + taxonId + '"]')
            || null;
        try {
            const payload = await requestJson(
                apiBase + '/taxonomy/' + encodeURIComponent(taxonId) + '/normalization-review');
            const review = payload && payload.review;
            if (!review || review.splitSuggested !== true
                || !Array.isArray(review.components) || review.components.length < 2) {
                state.taxonomyNormalizationSource = null;
                setStatus('No normalization review is available for that term.', 'error');
                return;
            }
            if (state.taxonomyNormalizationReview) {
                clearTaxonomyReviewDecisions(state.taxonomyNormalizationReview.sourceTaxonId);
            }
            const sourceTaxonId = payload.sourceTaxonId || taxonId;
            state.taxonomyNormalizationReview = {
                sourceTaxonId: sourceTaxonId,
                revision: payload.revision || '',
                review: { ...review, signature: taxonomySignature(sourceTaxonId) }
            };
            const taxon = (state.taxonomy || []).find(entry => entry.id === sourceTaxonId);
            if (taxon) fillTaxonForm(taxon);
            renderCompositeReview();
            setStatus('Review the components, then approve or cancel. Nothing is written yet.', 'success');
        } catch (error) {
            state.taxonomyNormalizationSource = null;
            setStatus(error.message || 'The normalization review could not be opened.', 'error');
        } finally {
            state.taxonomyNormalizationBusy = false;
        }
    }

    function cancelTaxonNormalization() {
        const active = state.taxonomyNormalizationReview;
        if (!active) return;
        const sourceTaxonId = active.sourceTaxonId;
        clearTaxonomyReviewDecisions(sourceTaxonId);
        state.taxonomyNormalizationReview = null;
        renderCompositeReview();
        restoreNormalizationFocus(sourceTaxonId);
        setStatus('Normalization review canceled. Nothing was saved.', 'success');
    }

    function readRegionDirectory(regions) {
        const names = {};
        (Array.isArray(regions) ? regions : []).forEach(region => {
            if (region && region.slug) names[region.slug] = region.name || region.slug;
        });
        state.regionNames = names;
    }

    function regionName(slug) {
        return state.regionNames[slug] || slug;
    }

    function matchesRegion(item) {
        if (state.country) return (item.countryIds || []).includes(state.country);
        if (state.region === 'all') return true;
        if (state.region === 'global') return isUniversal(item);
        const scopes = item.browseScopes ?? item.regions ?? [];
        return scopes.includes(state.region) && scopes.includes(state.continent || state.region);
    }

    function isUniversal(item) {
        return (item.browseScopes ?? item.regions ?? []).length === 0;
    }

    // The world map is a separate, fairly large asset. It is fetched the first
    // time the Genre Intelligence tab is actually shown rather than being inlined,
    // so other AutoTag tabs never pay for the map.
    const regionMapUrl = '/images/world/world-regions.svg';
    let regionMapRequest = null;

    function sanitizeRegionSvg(markup) {
        // The generated asset contains only an SVG header and country paths.
        // Rebuild those primitives; never parse a network response as XML/HTML.
        if (typeof markup !== 'string' || markup.length > 2 * 1024 * 1024 || /<!DOCTYPE/i.test(markup)) return null;
        const header = markup.match(/<svg\b([^>]*)>/);
        if (!header) return null;
        const namespace = 'http://www.w3.org/2000/svg';
        const svg = document.createElementNS(namespace, 'svg');
        const rootAttributes = new Set(['viewBox', 'preserveAspectRatio', 'aria-hidden', 'focusable', 'role']);
        const pathAttributes = new Set(['d', 'data-country', 'data-regions']);
        function copyAttributes(attributes, target, allowed) {
            for (const match of attributes.matchAll(/([a-zA-Z][a-zA-Z-]*)="([^"]*)"/g)) {
                const name = match[1], value = match[2];
                if (!allowed.has(name) || /[&<>]/.test(value)) continue;
                target.setAttribute(name, value);
            }
        }
        copyAttributes(header[1], svg, rootAttributes);
        let count = 0;
        for (const match of markup.matchAll(/<path\b([^>]*?)\/?>/g)) {
            if (++count > 1000) return null;
            const path = document.createElementNS(namespace, 'path');
            copyAttributes(match[1], path, pathAttributes);
            svg.appendChild(path);
        }
        return count ? svg : null;
    }

    function ensureRegionMap() {
        const host = byId('pgRegionMap');
        if (!host || typeof fetch !== 'function') return;
        if (typeof host.querySelector !== 'function' || typeof host.prepend !== 'function') return;

        if (host.querySelector('svg')) return;
        if (!regionMapRequest) {
            regionMapRequest = fetch(regionMapUrl, { credentials: 'same-origin', cache: 'force-cache' })
                .then(response => (response && response.ok ? response.text() : ''))
                .then(markup => {
                    const svg = sanitizeRegionSvg(markup);
                    if (svg) {
                        host.prepend(svg);
                        bindMapCountries();
                    }
                })
                .catch(() => { regionMapRequest = null; });
        }
    }

    function bindRegionMapLoading() {
        const host = byId('pgRegionMap');
        if (!host) return;
        host.addEventListener('click', event => {
            const country = event.target.closest('path[data-pg-country]')?.dataset.pgCountry;
            if (country) setCountry(state.country === country ? '' : country);
        });
        byId('pgCountryFilter')?.addEventListener('change', event => setCountry(event.target.value));

        const panel = byId('autotag-genre-intelligence-panel');
        if (panel && panel.classList && typeof panel.classList.contains === 'function'
            && panel.classList.contains('active')) {
            ensureRegionMap();
            return;
        }

        // The map belongs to the AutoTag Genre Intelligence tab, so wait for it.
        const tabs = byId('autotagTabs');
        if (tabs && typeof tabs.addEventListener === 'function') {
            tabs.addEventListener('shown.bs.tab', event => {
                const trigger = event.target;
                if (trigger && trigger.dataset && trigger.dataset.bsTarget === '#autotag-genre-intelligence-panel') {
                    ensureRegionMap();
                }
            });
        }
    }

    function readCountryDirectory(countries) {
        state.countries = Array.isArray(countries) ? countries : [];
        const select = byId('pgCountryFilter');
        if (select) {
            select.innerHTML = '<option value="">No country filter</option>' +
                state.countries.map(country => '<option value="' + escapeAttribute(country.slug) +
                    '">' + escapeHtml(country.name) + '</option>').join('');
        }
        bindMapCountries();
    }

    function bindMapCountries() {
        const codes = new Map(state.countries.map(country => [country.code, country]));
        byId('pgRegionMap')?.querySelectorAll?.('svg path[data-country]').forEach(path => {
            const country = codes.get(path.dataset.country);
            if (!country) return;
            path.dataset.pgCountry = country.slug;
            let title = path.querySelector('title');
            if (!title) {
                title = document.createElementNS('http://www.w3.org/2000/svg', 'title');
                path.appendChild(title);
            }
            title.textContent = country.name;
        });
        renderRegionMap();
    }

    function renderRegionMap() {
        const host = byId('pgRegionMap');
        if (host && host.dataset) {
            const continent = state.browseContinents.get(state.continent);
            const region = continent?.regions.find(item => item.slug === state.region);
            const scoped = !!continent && !state.country;
            const continentCountries = new Set(continent?.countryIds || []);
            const regionCountries = new Set(region?.countryIds || []);
            host.dataset.activeRegion = state.region;
            host.dataset.activeCountry = state.country;
            host.dataset.browseScope = String(scoped);
            host.querySelectorAll?.('svg path[data-country]').forEach(path => {
                const country = path.dataset.pgCountry;
                const inRegion = !region || (regionCountries.size
                    ? regionCountries.has(country)
                    : (path.dataset.regions || '').split(/\s+/).includes(region.slug));
                path.classList.toggle('pg-browse-country', scoped && continentCountries.has(country) && inRegion);
            });
            host.querySelector?.('.pg-country-selected')?.classList.remove('pg-country-selected');
            if (state.country) {
                host.querySelector('[data-pg-country="' + CSS.escape(state.country) + '"]')
                    ?.classList.add('pg-country-selected');
            }
        }
        const select = byId('pgCountryFilter');
        if (select) select.value = state.country;
    }

    function setCountry(country) {
        const destination = country && state.countries.find(item => item.slug === country)?.browseTab;
        const region = state.browseContinents.get(destination)?.regions.find(item => item.slug === state.region);
        if (destination && (destination !== state.continent || (region && !region.countryIds.includes(country)))) {
            byId('pgRegionTab-' + destination)?.click();
        }
        state.country = country;
        renderRegionMap();
        taxonomyFilterChanged();
    }

    function readBrowseContinents(continents) {
        state.browseContinents = new Map((continents || []).map(continent => [continent.slug, continent]));
        renderBrowseRegions();
    }

    function renderBrowseRegions() {
        const row = byId('pgBrowseRegions');
        if (!row) return;
        const continent = state.browseContinents.get(state.continent);
        row.hidden = !continent;
        row.innerHTML = continent ? [continent, ...continent.regions].map(region => {
            const label = region === continent ? 'All ' + continent.name : region.name;
            return '<button type="button" class="action-btn action-btn-sm" data-pg-browse-region="' +
                escapeAttribute(region.slug) + '" aria-pressed="' + (region.slug === state.region) + '">' +
                escapeHtml(label) + '</button>';
        }).join('') : '';
    }

    function bindRegions() {
        const tabs = byId('genreIntelligenceRegionTabs');
        if (!tabs || typeof tabs.addEventListener !== 'function') return;

        const row = byId('pgBrowseRegions');
        row?.addEventListener('click', event => {
            const trigger = event.target.closest('[data-pg-browse-region]');
            if (!trigger) return;
            state.region = trigger.dataset.pgBrowseRegion;
            row.querySelectorAll('[data-pg-browse-region]').forEach(button =>
                button.setAttribute('aria-pressed', String(button === trigger)));
            setCountry('');
        });

        // A tab change is presentation only. It re-renders the same taxonomy and
        // touches nothing the resolver can observe.
        // Both handlers do the same idempotent work: shown.bs.tab does not always
        // fire for a tab whose pane has no visible content, so relying on it alone
        // left the table and the scope hint describing the previous region.
        const apply = event => {
            const trigger = event.target.closest('[data-pg-region]');
            if (!trigger) return;
            const continent = trigger.dataset.pgRegion || 'global';
            if (event.type === 'shown.bs.tab' && !trigger.classList.contains('active')) return;
            if (state.continent === continent &&
                (event.type !== 'click' || (state.region === continent && !state.country))) return;
            state.region = state.continent = continent;
            renderBrowseRegions();
            setCountry('');
        };

        // Capture runs before Bootstrap moves the active class. The region comes
        // from the clicked tab, never from whichever tab is still marked active.
        tabs.addEventListener('click', apply);
        tabs.addEventListener('click', apply, true);
        tabs.addEventListener('show.bs.tab', apply);
        tabs.addEventListener('shown.bs.tab', apply);
    }

    /// Wires the vocabulary filters, sort and pager.
    ///
    /// Every filter goes through the same reset so that changing one can never leave
    /// the table showing an empty page beyond the end of a shorter result set.
    function bindTaxonomyControls() {
        ['pgTaxonomySearch', 'pgTaxonomyKindFilter', 'pgTaxonomyOriginFilter', 'pgTaxonomySort']
            .forEach(id => byId(id)?.addEventListener('input', taxonomyFilterChanged));

        byId('pgTaxonomyPageSize')?.addEventListener('change', event => {
            const requested = Number(event.target.value);
            taxonomyPage.size = TAXONOMY_PAGE_SIZES.includes(requested) ? requested : 100;
            taxonomyFilterChanged();
        });

        byId('pgTaxonomyPrev')?.addEventListener('click', () => {
            if (taxonomyPage.number <= 1) return;
            taxonomyPage.number -= 1;
            renderTaxonomy();
        });

        byId('pgTaxonomyNext')?.addEventListener('click', () => {
            taxonomyPage.number += 1;
            renderTaxonomy();
        });
    }

    function collectTaxonRegions() {
        const boxes = document.querySelectorAll('[data-pg-region-option]');
        const selected = [];
        (boxes || []).forEach(box => {
            if (box.checked && box.value) selected.push(box.value);
        });
        return selected;
    }

    function fillTaxonRegions(regions) {
        const wanted = new Set(Array.isArray(regions) ? regions : []);
        (document.querySelectorAll('[data-pg-region-option]') || []).forEach(box => {
            box.checked = wanted.has(box.value);
        });
    }

    function renderRegionScopeHint() {
        const hint = byId('pgRegionScopeHint');
        if (!hint) return;
        if (state.country) {
            const country = state.countries.find(item => item.slug === state.country);
            hint.textContent = 'Showing taxonomy terms associated with ' + country?.name + ' only.';
            return;
        }
        if (state.region !== 'global' && state.region !== 'all') {
            const continent = state.browseContinents?.get(state.continent);
            const scope = continent?.regions.find(region => region.slug === state.region) ?? continent;
            const tabName = byId('pgRegionTab-' + state.region)?.textContent.trim();
            hint.textContent = 'Showing taxonomy terms associated with ' + (scope?.name || tabName || regionName(state.region)) + '.';
            return;
        }
        const query = (byId('pgTaxonomySearch')?.value || '').trim();
        if (query) {
            const view = state.region === 'all' ? 'All'
                : state.region === 'global' ? 'Global'
                    : regionName(state.region);
            hint.textContent = 'Searching every region for “' + query + '”. Clear the search to return to the ' + view + ' view.';
            return;
        }
        if (state.region === 'all') {
            hint.textContent = 'Showing every taxonomy term once. Pick a region to narrow the vocabulary.';
            return;
        }
        if (state.region === 'global') {
            hint.textContent = 'Showing global and universal terms. Pick a region to see the vocabulary filed under it.';
            return;
        }
    }

    function bindTaxonomy() {
        byId('pgTaxonomySearch')?.addEventListener('input', renderTaxonomy);
        byId('pgTaxonomyKindFilter')?.addEventListener('change', renderTaxonomy);
        byId('pgTaxonReset')?.addEventListener('click', resetTaxonForm);

        byId('pgSelectAllTaxa')?.addEventListener('change', event => {
            const checked = event.target.checked === true;
            document.querySelectorAll('[data-pg-select-taxon]').forEach(input => {
                input.checked = checked;
                const row = input.closest?.('[data-pg-taxon]');
                row?.classList?.toggle?.('gi-row-selected', checked);
            });
            updateSelectedCount();
        });

        // Kind and research are edited on the row. Marking the row dirty lets the
        // save collect only what the user actually changed.
        byId('pgTaxonomyTable')?.addEventListener('input', event => {
            if (!event.target.matches?.('[data-pg-picker-search]')) return;
            const query = String(event.target.value || '').trim().toLowerCase();
            const menu = event.target.closest?.('.pg-picker-menu');
            menu?.querySelectorAll('.pg-picker-option').forEach(node => {
                node.hidden = query.length > 0 && !String(node.textContent || '').toLowerCase().includes(query);
            });
        });

        byId('pgTaxonomyTable')?.addEventListener('change', event => {
            if (!byId('personalGenrePage')?.classList.contains('pg-editing')) return;
            if (!event.target.matches?.('[data-pg-kind], [data-pg-research-field], [data-pg-original-name]')) return;
            const row = event.target.closest?.('[data-pg-taxon]');
            if (!row?.dataset) return;
            row.dataset.pgEdited = 'true';
            syncRowEdit(row);
        });

        byId('pgTaxonForm')?.addEventListener('submit', async event => {
            event.preventDefault();
            // A save opened from a split review must return to that review with
            // only its own component resolved; capture it before the form resets.
            const review = state.reviewEditor;
            // An add from the explicit taxonomy review is not created here.
            // Approval owns creation, so this form must neither pre-create the
            // taxon nor bump the settings revision the preview is pinned to.
            const taxonomyReviewAdd = Boolean(review && state.taxonomyNormalizationReview
                && review.signature === taxonomySignature(state.taxonomyNormalizationReview.sourceTaxonId));
            if (!state.settings) {
                setStatus('Genre settings are not loaded. Reload the vocabulary before saving.', 'error');
                return;
            }

            // One save button covers the whole section. Writing rules and
            // blocked genres are saved every time, even when no vocabulary
            // term is being added or updated, so editing either on its own
            // never requires an ID or name.
            if (!taxonomyReviewAdd) {
                try {
                    await saveSettings(collectSettings());
                } catch (error) {
                    setStatus(error.message, 'error');
                    return;
                }
            }

            const id = byId('pgTaxonId').value.trim();
            const name = byId('pgTaxonName').value.trim();
            if (!id && !name) {
                if (taxonomyReviewAdd) {
                    setStatus('Enter an ID and Original name to add this component.', 'error');
                    return;
                }
                setStatus('Writing rules and blocked genres saved.', 'success');
                return;
            }
            if (!id || !name) {
                setStatus(taxonomyReviewAdd
                    ? 'Enter both ID and Original name to add this component.'
                    : 'Enter both ID and Original name to add or update a vocabulary term; writing rules and blocked genres were saved.', 'error');
                return;
            }

            const kindValue = byId('pgTaxonKind').value;
            if (review && !['genre', 'style'].includes(kindValue)) {
                setStatus('A split review addition must be a Genre or a Style.', 'error');
                return;
            }
            if (['label', 'era', 'region', 'place', 'country'].includes(kindValue)) {
                try {
                    state.options = await requestJson(apiBase + '/vocabulary-options', {
                        method: 'POST',
                        body: JSON.stringify({ kind: kindValue, slug: id, name: name })
                    });
                    state.pickerOptionHtml = {};
                    resetTaxonForm();
                    setStatus('Added research value "' + name + '". You can now select it on a row.', 'success');
                } catch (error) {
                    setStatus(error.message, 'error');
                }
                return;
            }

            const form = byId('pgTaxonForm');
            const existingId = form?.dataset.pgExistingTaxon;
            const existing = state.taxonomy.find(item => item.id === existingId);
            const payload = {
                id: id,
                name: name,
                kind: kindToNumber(byId('pgTaxonKind').value),
                parentIds: splitCsv(byId('pgTaxonParents').value),
                contextOnly: existing?.contextOnly === true,
                aliases: splitCsv(byId('pgTaxonAliases').value),
                regions: collectTaxonRegions()
            };
            if (existing && !taxonomyReviewAdd) {
                const edit = draftFor(existing.id);
                edit.originalName = name;
                edit.kind = kindToNumber(byId('pgTaxonKind').value);
                edit.parentIds = splitCsv(byId('pgTaxonParents').value);
                edit.aliases = splitCsv(byId('pgTaxonAliases').value);
                try {
                    await saveVocabularyEdits();
                    if (!existing.builtIn) {
                        await requestJson(apiBase + '/taxonomy/custom', {
                            method: 'POST',
                            body: JSON.stringify(payload)
                        });
                        await reloadTaxonomy();
                    }
                    resetTaxonForm();
                    setStatus('Original name and aliases for "' + name + '" saved.', 'success');
                } catch (error) {
                    setStatus(error.message, 'error');
                }
                return;
            }

            try {
                // The explicit taxonomy review records the proposed term and
                // lets approval create it atomically with the split rule. Any
                // other flow still creates the taxon before recording its outcome.
                if (!taxonomyReviewAdd) {
                    await requestJson(apiBase + '/taxonomy/custom', {
                        method: 'POST',
                        body: JSON.stringify(payload)
                    });
                }
                if (review) {
                    state.splitDecisions[splitKey(review.signature, review.index, review.raw)] = {
                        action: 'add',
                        targetTaxonId: id,
                        name: name,
                        kind: kindValue,
                        parentIds: payload.parentIds,
                        aliases: payload.aliases,
                        regions: payload.regions
                    };
                }
                resetTaxonForm();
                if (review) closeReviewEditor();
                if (!taxonomyReviewAdd) await reloadTaxonomy();
                if (review) {
                    renderCompositeReview();
                    setStatus(taxonomyReviewAdd
                        ? 'Added "' + name + '" to the review. Approve the normalization to create it.'
                        : 'Added "' + name + '" and returned to the split review.', 'success');
                } else {
                    setStatus('Custom taxon "' + name + '" saved.', 'success');
                }
            } catch (error) {
                setStatus(error.message, 'error');
            }
        });

        byId('pgTaxonomyTable')?.addEventListener('click', async event => {
            const action = event.target.closest?.('[data-pg-table-action]');
            if (action) {
                const which = action.dataset.pgTableAction;
                if (which === 'retry') void loadAll();
                if (which === 'clear-filters') clearTaxonomyFilters();
                if (which === 'add-taxon') {
                    const details = byId('pgTaxonDetails');
                    if (details) details.open = true;
                }
                return;
            }

            if (event.target.matches?.('[data-pg-select-taxon]')) {
                updateSelectedCount();
                const row = event.target.closest?.('[data-pg-taxon]');
                row?.classList?.toggle?.('gi-row-selected', event.target.checked === true);
                return;
            }

            const trigger = event.target.closest?.('[data-pg-picker-trigger]');
            if (trigger) {
                const menu = trigger.closest('.pg-picker')?.querySelector('.pg-picker-menu');
                const wasHidden = menu?.hidden === true;
                document.querySelectorAll('#pgTaxonomyTable .pg-picker-menu').forEach(node => { node.hidden = true; });
                if (menu) {
                    menu.hidden = !wasHidden;
                    if (wasHidden) {
                        const list = menu.querySelector('.pg-picker-options');
                        const key = trigger.dataset.pgPickerTrigger;
                        if (list && !list.childElementCount) {
                            list.innerHTML = pickerOptionHtml(key, list.dataset.pgOptionKey,
                                trigger.closest('[data-pg-taxon]'));
                        }
                        const search = menu.querySelector('.pg-picker-search');
                        if (search) { search.value = ''; search.focus(); }
                        menu.querySelectorAll('.pg-picker-option').forEach(node => { node.hidden = false; });
                    }
                }
                return;
            }

            const option = event.target.closest?.('[data-pg-picker-option]');
            if (option) {
                if (option.dataset.pgPickerOption === 'proposal-target') {
                    const picker = option.closest('.pg-picker');
                    const target = picker?.querySelector('[data-pg-proposal-target]');
                    const trigger = picker?.querySelector('[data-pg-picker-trigger]');
                    if (target && trigger) {
                        target.value = option.dataset.pgOptionValue;
                        trigger.textContent = option.textContent;
                        picker.querySelector('.pg-picker-menu').hidden = true;
                        trigger.focus();
                    }
                    return;
                }
                applyPickerSelection(
                    option.closest('[data-pg-taxon]'),
                    option.dataset.pgPickerOption,
                    option.dataset.pgOptionValue);
                return;
            }

            const pickerRemove = event.target.closest?.('[data-pg-remove-picker]');
            if (pickerRemove) {
                applyPickerRemove(
                    pickerRemove.closest('[data-pg-taxon]'),
                    pickerRemove.dataset.pgRemovePicker,
                    pickerRemove.dataset.pgPickerValue);
                return;
            }

            const normalize = event.target.closest('[data-pg-normalize-taxon]');
            if (normalize) {
                event.preventDefault();
                void openTaxonNormalization(normalize.dataset.pgNormalizeTaxon, normalize);
                return;
            }

            const edit = event.target.closest('[data-pg-edit-taxon]');
            if (edit) {
                const taxon = state.taxonomy.find(item => item.id === edit.dataset.pgEditTaxon);
                if (taxon) fillTaxonForm(taxon);
                return;
            }

            if (handleVocabularyTokenClick(event)) return;

            const remove = event.target.closest('[data-pg-delete-taxon]');
            if (!remove) return;
            const id = remove.dataset.pgDeleteTaxon;
            if (!id || !await confirmAction(
                'Delete custom Personal Genre taxon "' + id + '"?',
                'Delete custom taxon?')) return;

            try {
                await requestJson(apiBase + '/taxonomy/custom/' + encodeURIComponent(id), { method: 'DELETE' });
                await reloadTaxonomy();
                setStatus('Custom taxon "' + id + '" deleted.', 'success');
            } catch (error) {
                setStatus(error.message, 'error');
            }
        });
    }

    function isVocabularyEditing() {
        return byId('personalGenrePage')?.classList.contains('pg-editing') === true;
    }

    function taxonomyUrl(includeResearch) {
        return apiBase + '/taxonomy' + (includeResearch ? '?includeResearch=true' : '');
    }

    async function reloadTaxonomy() {
        const includeResearch = isVocabularyEditing();
        const taxonomy = await requestJson(taxonomyUrl(includeResearch));
        state.taxonomy = Array.isArray(taxonomy && taxonomy.taxa) ? taxonomy.taxa : [];
        readRegionDirectory(taxonomy && taxonomy.regions);
        readBrowseContinents(taxonomy && taxonomy.browseContinents);
        readCountryDirectory(taxonomy && taxonomy.countries);
        state.researchLoaded = includeResearch;
        state.options = null;
        if (isVocabularyEditing()) {
            await Promise.all([ensureResearch(), ensureVocabularyOptions()]);
        }
        renderTaxonomy();
        scheduleTaxonSelects();
        renderDecisions();
    }

    /// Research is not part of the browse payload. It is fetched once, when the
    /// user actually opens edit mode, so the first paint does not wait on it.
    async function ensureResearch() {
        if (state.researchLoaded) return;
        const taxa = state.taxonomy;
        if (state.researchRequest?.taxa === taxa) return state.researchRequest.promise;
        const promise = requestJson(taxonomyUrl(true)).then(payload => {
            if (state.taxonomy !== taxa) return;
            const byIdMap = new Map((payload && payload.taxa || []).map(item => [item.id, item.research || null]));
            taxa.forEach(item => {
                if (byIdMap.has(item.id)) item.research = byIdMap.get(item.id);
            });
            state.researchLoaded = true;
        }).finally(() => {
            if (state.researchRequest?.taxa === taxa) state.researchRequest = null;
        });
        state.researchRequest = { taxa, promise };
        return promise;
    }

    /// The closed vocabularies are fetched once, like research, and never typed
    /// into. A newly created option replaces this cache immediately.
    async function ensureVocabularyOptions() {
        if (state.options) return;
        state.options = await requestJson(apiBase + '/vocabulary-options') || {};
        state.pickerOptionHtml = {};
        if (byId('personalGenrePage')?.classList.contains('pg-editing')) renderTaxonomy();
    }

    /// Page state for the vocabulary table.
    ///
    /// Held in the script only. Filtering and sorting run over the whole vocabulary
    /// first and paging is applied to that result, so a term on any page stays
    /// reachable by search and no page holds a slice of a different ordering.
    const taxonomyPage = { number: 1, size: 100 };

    const TAXONOMY_PAGE_SIZES = [50, 100, 250];

    /// Every filter that narrows the vocabulary, so a change can reset the page.
    function taxonomyFilterChanged() {
        taxonomyPage.number = 1;
        renderTaxonomy();
    }

    function clearTaxonomyFilters() {
        const search = byId('pgTaxonomySearch');
        if (search) search.value = '';
        ['pgTaxonomyKindFilter', 'pgTaxonomyOriginFilter'].forEach(id => {
            const select = byId(id);
            if (select) select.value = '';
        });
        // The empty state can be caused by a geographic scope, so Clear filters
        // has to reset that too, not only search, kind and origin.
        state.country = '';
        state.region = state.continent = 'global';
        (document.querySelectorAll?.('[data-pg-region]') || []).forEach(button => {
            const active = button.dataset?.pgRegion === 'global';
            button.classList?.toggle?.('active', active);
            button.setAttribute?.('aria-selected', String(active));
        });
        if (typeof renderBrowseRegions === 'function') renderBrowseRegions();
        if (typeof renderRegionMap === 'function') renderRegionMap();
        taxonomyPage.number = 1;
        renderTaxonomy();
    }

    function updateSelectedCount() {
        const label = byId('pgSelectedCount');
        if (label) {
            label.textContent = String(document.querySelectorAll('[data-pg-select-taxon]:checked').length);
        }
    }

    /// Reads the research pickers back into the shape the settings API stores.
    /// Values come from hidden inputs written by picker selections, never from
    /// typed text; an empty single value clears that note.
    function collectResearch(row) {
        const readAll = key => [...row.querySelectorAll('input[data-pg-research-field="' + key + '"]')]
            .map(field => String(field.value || ''))
            .filter(Boolean);
        const read = key => readAll(key)[0] || '';
        return {
            status: read('status'),
            labels: readAll('labels'),
            era: read('era'),
            regionTokens: readAll('regionTokens'),
            places: readAll('places'),
            countries: readAll('countries')
        };
    }

    /// A row edit is captured on the draft so the next save carries it, whether
    /// the save comes from the toolbar or from an alias/parent action on the row.
    function syncRowEdit(row) {
        const id = row?.dataset?.pgTaxon;
        if (!id) return;
        const edit = draftFor(id);
        const kindSelect = row.querySelector('[data-pg-kind]');
        if (kindSelect) edit.kind = kindToNumber(kindSelect.value);
        const originalName = row.querySelector('[data-pg-original-name]');
        if (originalName) edit.originalName = String(originalName.value || '').trim();
        if (row.querySelector('[data-pg-research-field]')) edit.research = collectResearch(row);
    }

    function saveRowEdit(row) {
        if (!row?.dataset) return;
        // The picker already wrote the exact edit. Clear the dirty marker so the
        // save sweep cannot re-read stale hidden inputs and overwrite it.
        delete row.dataset.pgEdited;
        void saveVocabularyEdits().catch(error => setStatus(error.message, 'error'));
    }

    /// Redraw only the picker that changed. Re-rendering the table after every
    /// click closed the list and hid the fact that several values can be added.
    function refreshResearchPicker(row, key, values, keepOpen) {
        const picker = row?.querySelector?.('.pg-picker[data-pg-picker="' + key + '"]');
        if (!picker) return;
        const counterpart = linkedPickerField(key);
        if (counterpart) {
            row.querySelector('.pg-picker[data-pg-picker="' + counterpart + '"] .pg-picker-options')
                ?.replaceChildren();
        }
        const optionKey = picker.querySelector('.pg-picker-options')?.dataset.pgOptionKey || key;
        const query = picker.querySelector('.pg-picker-search')?.value || '';
        picker.outerHTML = renderPicker({
            key: key, label: key, optionKey: optionKey, research: true,
            multiple: MULTIPLE_RESEARCH.has(key), values: values
        });
        const next = row.querySelector('.pg-picker[data-pg-picker="' + key + '"]');
        const menu = next?.querySelector('.pg-picker-menu');
        const options = menu?.querySelector('.pg-picker-options');
        if (options && keepOpen) options.innerHTML = pickerOptionHtml(key, optionKey, row);
        if (!menu) return;
        menu.hidden = !keepOpen;
        const search = menu.querySelector('.pg-picker-search');
        if (search) {
            search.value = query;
            if (keepOpen) search.focus();
        }
        menu.querySelectorAll('.pg-picker-option').forEach(node => {
            node.hidden = query.length > 0 &&
                !String(node.textContent || '').toLowerCase().includes(query.toLowerCase());
        });
    }

    function applyPickerSelection(row, key, value) {
        const id = row?.dataset?.pgTaxon;
        if (!id || !value) return;
        const edit = draftFor(id);

        if (key === 'parent' || key === 'alias') {
            const list = key === 'alias' ? 'aliases' : 'parentIds';
            edit[list] = edit[list] || [];
            if (!edit[list].some(item => String(item).toLowerCase() === value.toLowerCase())) {
                edit[list].push(value);
            }
            saveRowEdit(row);
            return;
        }

        // Start from what the row already shows so one field change does not
        // clear the other associations.
        // The visible hidden inputs are the current state of every association,
        // including changes made in this session. A stored draft can be older
        // than the row, so read the row rather than freezing an empty draft.
        const research = collectResearch(row);
        const multiple = MULTIPLE_RESEARCH.has(key);
        if (multiple) {
            research[key] = research[key] || [];
            if (!research[key].some(item => String(item).toLowerCase() === value.toLowerCase())) {
                research[key].push(value);
            }
        } else {
            research[key] = value;
        }
        edit.research = research;
        refreshResearchPicker(row, key, multiple ? research[key] : [value], multiple);
        if (row.dataset) row.dataset.pgEdited = 'true';
        setStatus(multiple
            ? 'Association added. Add more here, then save the vocabulary.'
            : 'Association updated. Save the vocabulary to keep it.', 'success');
    }

    function applyPickerRemove(row, key, value) {
        const id = row?.dataset?.pgTaxon;
        if (!id) return;
        const edit = draftFor(id);
        // The visible hidden inputs are the current state of every association,
        // including changes made in this session. A stored draft can be older
        // than the row, so read the row rather than freezing an empty draft.
        const research = collectResearch(row);
        const multiple = MULTIPLE_RESEARCH.has(key);
        if (!multiple) {
            research[key] = '';
        } else {
            research[key] = (research[key] || []).filter(item =>
                String(item).toLowerCase() !== value.toLowerCase());
        }
        edit.research = research;
        refreshResearchPicker(row, key, multiple ? research[key] : [], multiple);
        if (row.dataset) row.dataset.pgEdited = 'true';
        setStatus(multiple
            ? 'Association removed. Save the vocabulary to keep the change.'
            : 'Association cleared. Save the vocabulary to keep the change.', 'success');
    }

    /// Skeleton rows shape the table while the catalogue loads, so the page does
    /// not jump when the real rows arrive.
    function renderTaxonomyLoading() {
        const body = byId('pgTaxonomyBody');
        if (body) body.innerHTML = renderTaxonomyState('loading');
    }

    /// The four states a reference table actually has. Each one is a row in the
    /// same table, so the surrounding card and pager keep their shape.
    function renderTaxonomyState(kind, detail) {
        const cell = (content, extraClass) =>
            '<tr><td colspan="9" class="pg-table-state ' + (extraClass || '') + '">' + content + '</td></tr>';
        const button = (action, label, modifier) =>
            '<button class="action-btn action-btn-sm ' + (modifier || '') + '" type="button" data-pg-table-action="' + action + '">' + label + '</button>';
        if (kind === 'loading') {
            const skeleton = '<div class="pg-skeleton" style="width:72%"></div>';
            return cell('<div>' + skeleton + '</div><div>' + skeleton + '</div><div>' + skeleton + '</div>');
        }
        if (kind === 'error') {
            return cell(
                '<h4>The vocabulary could not be loaded</h4>' +
                '<p>' + escapeHtml(detail || 'Check the connection and try again.') + '</p>' +
                button('retry', 'Retry'),
                'pg-table-state--error');
        }
        if (kind === 'empty') {
            return cell(
                '<h4>Nothing filed under this region yet</h4>' +
                '<p>This region has no vocabulary. Switch to Global, or add a custom term and file it here.</p>' +
                button('add-taxon', 'Add a custom term'));
        }
        if (kind === 'empty-scope') {
            return cell(
                '<h4>Nothing filed under ' + escapeHtml(detail) + '</h4>' +
                '<p>Clear the geographic filter, or choose another region or country.</p>' +
                button('clear-filters', 'Clear filters'));
        }
        return cell(
            '<h4>No terms match these filters</h4>' +
            '<p>Try a different search, or clear the kind and origin filters.</p>' +
            button('clear-filters', 'Clear filters'));
    }

    function renderTaxonomy() {
        const body = byId('pgTaxonomyBody');
        if (!body) return;
        renderCompositeReview();
        const query = (byId('pgTaxonomySearch')?.value || '').trim().toLowerCase();
        const queryKey = spellingKey(query);
        const kind = (byId('pgTaxonomyKindFilter')?.value || '').trim().toLowerCase();
        const origin = (byId('pgTaxonomyOriginFilter')?.value || '').trim().toLowerCase();
        const sort = byId('pgTaxonomySort')?.value || 'name';

        renderRegionScopeHint();

        // Global search spans the taxonomy; geographic selections stay scoped.
        const filtered = state.taxonomy.filter(item => {
            if ((!query || state.country || state.region !== 'global') && !matchesRegion(item)) return false;
            if (kind && String(item.kind || '').toLowerCase() !== kind) return false;
            if (origin && taxonomyOrigin(item) !== origin) return false;
            if (!query) return true;
            const values = [
                item.id, item.name, item.displayName, item.kind
            ].concat(item.parentIds || [], item.aliases || [], item.regions || []);
            return values.join(' ').toLowerCase().includes(query)
                || (queryKey && values.some(value => spellingKey(value).includes(queryKey)));
        });

        // Sorting also applies to the whole filtered set.
        const sorted = filtered.slice().sort(comparatorFor(sort));

        if (state.taxonomyLoading) {
            body.innerHTML = renderTaxonomyState('loading');
            renderTaxonomyPager(0, 0, 0);
            return;
        }
        if (state.taxonomyError) {
            body.innerHTML = renderTaxonomyState('error', state.taxonomyError);
            renderTaxonomyPager(0, 0, 0);
            return;
        }
        if (!state.taxonomy.length) {
            body.innerHTML = renderTaxonomyState('empty');
            renderTaxonomyPager(0, 0, 0);
            return;
        }
        if (!sorted.length) {
            const geographic = state.country || (state.region !== 'global' && state.region !== 'all');
            if (!query && !kind && !origin && geographic) {
                const scopeLabel = state.country
                    ? ((Array.isArray(state.countries)
                        ? state.countries.find(country => country.slug === state.country)?.name : null) || state.country)
                    : (state.browseContinents?.get?.(state.continent)?.regions
                            ?.find(region => region.slug === state.region)?.name
                        || byId('pgBrowseRegions')?.querySelector?.('[data-pg-browse-region="' + state.region + '"]')?.textContent.trim()
                        || byId('pgRegionTab-' + state.region)?.textContent.trim()
                        || regionName(state.region));
                body.innerHTML = renderTaxonomyState('empty-scope', scopeLabel);
            } else {
                body.innerHTML = renderTaxonomyState('filtered');
            }
            renderTaxonomyPager(0, 0, 0);
            return;
        }

        // Paging is applied last, and only the current page reaches the DOM.
        const total = sorted.length;
        const pageCount = Math.max(1, Math.ceil(total / taxonomyPage.size));
        if (taxonomyPage.number > pageCount) {
            taxonomyPage.number = pageCount;
        }
        const start = (taxonomyPage.number - 1) * taxonomyPage.size;
        const page = sorted.slice(start, start + taxonomyPage.size);

        body.innerHTML = page.map(renderTaxonomyRow).join('');
        renderTaxonomyPager(start + 1, Math.min(start + page.length, total), total);
    }

    // A collator created once per render thousands of localeCompare calls. Reuse
    // instances so sorting the 4,000-term vocabulary stays cheap on tab changes.
    const nameCollator = new Intl.Collator(undefined, { sensitivity: 'base' });
    const plainCollator = new Intl.Collator(undefined);

    function comparatorFor(sort) {
        const byName = (left, right) => nameCollator.compare(
            String(left.name || ''), String(right.name || ''));
        if (sort === 'kind') {
            return (left, right) =>
                plainCollator.compare(String(left.kind || ''), String(right.kind || '')) || byName(left, right);
        }
        if (sort === 'origin') {
            return (left, right) =>
                plainCollator.compare(taxonomyOrigin(left), taxonomyOrigin(right)) || byName(left, right);
        }
        if (sort === 'recent') {
            return (left, right) => String(right.id || '').localeCompare(String(left.id || ''));
        }
        return byName;
    }

    function spellingKey(value) {
        return String(value || '').toLowerCase().replace(/[^0-9a-z]/g, '');
    }

    function isRAndB(value) {
        const key = spellingKey(value);
        return key === 'rb' || key === 'rnb' || key === 'randb' || key === 'rhythmandblues';
    }

    function capWord(word) {
        const chars = [...word];
        if (chars.length === 0) return word;
        chars[0] = chars[0].toUpperCase();
        for (let c = 1; c < chars.length; c++) {
            const previous = chars[c - 1];
            const started = previous === '&' || (previous === '-' && /[A-Za-z]/.test(chars[c - 2] ?? ''));
            if (started && /[0-9A-Za-z]/.test(chars[c])) {
                chars[c] = chars[c].toUpperCase();
            }
        }
        return chars.join('');
    }

    /// Display capitalization for captured values. Aliases, parents and research
    /// values are capitalized exactly as they were observed (R&B family defaults
    /// to R&B), but the user's preferred spelling is NOT applied here — that
    /// belongs only to the Final name, which is what gets written to files.
    function displaySpelling(value) {
        const raw = String(value || '').trim();
        if (!raw) return raw;
        if (isRAndB(raw)) return 'R&B';
        return raw.split(/(\/|\s+)/).map(part => {
            if (!part || /^[\/\s]+$/.test(part)) return part;
            if (isRAndB(part)) return 'R&B';
            return capWord(part);
        }).join('');
    }

    function pickerOptions(key) {
        if (key === 'proposal-target') {
            return (state.taxonomy || []).filter(taxon =>
                ['genre', 'style', 'mood'].includes(String(taxon.kind).toLowerCase()))
                .map(taxon => ({ value: taxon.id, label: taxon.name || taxon.id,
                    kind: String(taxon.kind).toLowerCase() === 'genre' ? 'Genre'
                        : String(taxon.kind).toLowerCase() === 'mood' ? 'Mood' : 'Style' }))
                .sort((left, right) => left.label.localeCompare(right.label));
        }
        const options = state.options || {};
        return Array.isArray(options[key]) ? options[key] : [];
    }

    /// One closed-list picker. Typing filters the options; it never becomes a
    /// value. Only an option the user clicks is written into the edit.
    function renderPicker(config) {
        const values = (config.values || []).filter(Boolean);
        const chips = values.length
            ? values.map(value => {
                // Capitalize the displayed label and apply the user's preferred
                // spelling. The stored value in data-pg-token stays raw.
                const label = linkedPickerField(config.key)
                    ? pickerOptions(config.optionKey).find(option => option.value === value)?.label || value
                    : displaySpelling(value);
                const make = config.tokenKind === 'alias'
                    ? '<button class="action-btn action-btn-sm genre-intelligence-edit-only pg-chip-action pg-chip-make-original" type="button" data-pg-make-original="' +
                        escapeAttribute(value) + '" title="Make original" aria-label="Make original: ' +
                        escapeAttribute(value) + '"><i class="fas fa-star" aria-hidden="true"></i></button>'
                    : '';
                const remove = config.tokenKind
                    ? 'data-pg-remove-token="' + escapeAttribute(config.tokenKind) + '" data-pg-token="' + escapeAttribute(value) + '"'
                    : 'data-pg-remove-picker="' + escapeAttribute(config.key) + '" data-pg-picker-value="' + escapeAttribute(value) + '"';
                return '<span class="pg-token-chip"><span>' + escapeHtml(label) + '</span>' + make +
                    '<button class="genre-intelligence-edit-only pg-chip-action" type="button" ' + remove +
                    ' aria-label="Remove ' + escapeAttribute(label) + '">×</button></span>';
            }).join('')
            : '';

        // Research fields are read back from hidden inputs, so the same picker
        // works for both the token lists and the single-valued research notes.
        const hidden = config.proposal
            ? '<input type="hidden" data-pg-proposal-target value="" />'
            : config.research
            ? (config.multiple
                ? values.map(value => '<input type="hidden" data-pg-research-field="' + escapeAttribute(config.key) + '" value="' + escapeAttribute(value) + '" />').join('')
                : '<input type="hidden" data-pg-research-field="' + escapeAttribute(config.key) + '" value="' + escapeAttribute(values[0] || '') + '" />')
            : '';

        return '<div class="pg-picker' + (config.proposal ? ' pg-proposal-target' : '') + '" data-pg-picker="' + escapeAttribute(config.key) + '">' + hidden +
            '<div class="pg-token-chips">' + chips + '</div>' +
            '<div class="pg-picker-control genre-intelligence-edit-only">' +
            '<button class="action-btn action-btn-sm pg-picker-trigger" type="button" data-pg-picker-trigger="' +
            escapeAttribute(config.key) + (config.proposal
                ? '">Choose an existing term…</button></div>'
                : '">Choose</button></div>') +
            '<div class="pg-picker-menu" role="listbox" hidden>' +
            '<input type="text" class="pg-picker-search" data-pg-picker-search="' + escapeAttribute(config.key) +
            '" placeholder="Search…" aria-label="Search ' + escapeHtml(config.label || config.key) + '" />' +
            '<div class="pg-picker-options" data-pg-option-key="' +
            escapeAttribute(config.optionKey) + '"></div></div></div>';
    }

    /// Option lists are built only when a picker is actually opened, and cached
    /// per vocabulary key. Rendering thousands of options into 800 rows up front
    /// was the dominant cost of entering edit mode.
    function linkedPickerField(key) {
        if (key === 'countries') return 'regionTokens';
        if (key === 'regionTokens') return 'countries';
        return null;
    }

    function pickerOptionHtml(key, optionKey, row) {
        const cacheKey = key + '\u0000' + optionKey;
        const counterpart = linkedPickerField(key);
        if (key !== 'proposal-target' && !counterpart && state.pickerOptionHtml[cacheKey] !== undefined) {
            return state.pickerOptionHtml[cacheKey];
        }
        let options = pickerOptions(optionKey);
        if (counterpart && row) {
            const current = new Set([...row.querySelectorAll(
                'input[data-pg-research-field="' + counterpart + '"]')].map(input => input.value.toLowerCase()));
            if (current.size) {
                // East Africa members match both East Africa and Africa, so
                // they still come first when a row explicitly selects both.
                const matches = option => (option.linkedValues || [])
                    .filter(value => current.has(value.toLowerCase())).length;
                options = [...options].sort((left, right) => matches(right) - matches(left));
            }
        }
        const html = options.length
            ? options.map(option => {
                const value = typeof option === 'string' ? option : String(option.value ?? option.slug ?? '');
                const label = typeof option === 'string' ? option : String(option.label ?? option.name ?? value);
                const kind = option && option.kind ? '<small>' + escapeHtml(option.kind) + '</small>' : '';
                return '<button type="button" class="pg-picker-option" data-pg-picker-option="' +
                    escapeAttribute(key) + '" data-pg-option-value="' + escapeAttribute(value) + '">' +
                    escapeHtml(label) + kind + '</button>';
            }).join('')
            : '<div class="pg-picker-empty">No options yet. Add one first.</div>';
        if (key !== 'proposal-target' && !counterpart) state.pickerOptionHtml[cacheKey] = html;
        return html;
    }

    /// The form inputs for parents and aliases are searchable, but unlike the
    /// closed-list row pickers they remain plain text: a unique id or spelling
    /// the user types is accepted even when no suggestion matches.
    function tokenizeField(value) {
        return String(value || '').split(',').map(part => part.trim()).filter(Boolean);
    }

    function currentTokenQuery(input) {
        return String(input?.value || '').split(',').pop().trim();
    }

    function suggestionEntries(optionKey) {
        return pickerOptions(optionKey).map(option => {
            const value = typeof option === 'string'
                ? option
                : String(option?.value ?? option?.slug ?? option?.id ?? '');
            const label = typeof option === 'string'
                ? option
                : String(option?.label ?? option?.name ?? value);
            const kind = option && typeof option === 'object' && option.kind
                ? String(option.kind) : '';
            return { value: value, label: displaySpelling(label), kind: kind };
        }).filter(entry => entry.value);
    }

    function closeSuggestions(input) {
        if (!input?.id) return;
        const menu = byId(input.id + 'Suggestions');
        if (menu) menu.hidden = true;
        input.setAttribute?.('aria-expanded', 'false');
    }

    function renderSuggestions(input, optionKey) {
        const menu = input?.id ? byId(input.id + 'Suggestions') : null;
        if (!menu) return;
        const query = currentTokenQuery(input).toLowerCase();
        const chosen = new Set(tokenizeField(input.value).map(value => value.toLowerCase()));
        const matches = suggestionEntries(optionKey).filter(entry =>
            !chosen.has(entry.value.toLowerCase()) &&
            (!query || entry.label.toLowerCase().includes(query) || entry.value.toLowerCase().includes(query))
        ).slice(0, 12);

        if (!matches.length) {
            menu.innerHTML = '<div class="pg-picker-empty">' +
                (query ? 'No match — keep typing to add a unique value.' : 'Start typing to search.') +
                '</div>';
        } else {
            menu.innerHTML = matches.map(entry =>
                '<button type="button" class="gi-token-suggestion" data-pg-suggestion-value="' +
                escapeAttribute(entry.value) + '"><span>' + escapeHtml(entry.label) + '</span>' +
                (entry.kind ? '<small>' + escapeHtml(entry.kind) + '</small>' : '') +
                '</button>').join('');
        }
        menu.hidden = false;
        input.setAttribute?.('aria-expanded', 'true');
    }

    function bindTokenAutocomplete(inputId, optionKey) {
        const input = byId(inputId);
        if (!input) return;
        const menu = byId(inputId + 'Suggestions');
        const show = async () => {
            try {
                await ensureVocabularyOptions();
            } catch (error) {
                console.warn('Vocabulary suggestions unavailable.', error);
            }
            renderSuggestions(input, optionKey);
        };
        input.addEventListener('focus', () => { void show(); });
        input.addEventListener('input', () => { void show(); });
        input.addEventListener('blur', () => closeSuggestions(input));
        input.addEventListener('keydown', event => {
            if (event.key === 'Escape' || event.key === 'Enter' || event.key === 'Tab') {
                closeSuggestions(input);
            }
        });
        // Keep focus on the input while a suggestion is clicked, so the blur
        // handler cannot close the menu before the click lands.
        menu?.addEventListener('pointerdown', event => event.preventDefault());
        menu?.addEventListener('click', event => {
            const option = event.target.closest?.('[data-pg-suggestion-value]');
            if (!option) return;
            const tokens = tokenizeField(input.value);
            const query = currentTokenQuery(input);
            if (query) tokens[tokens.length - 1] = option.dataset.pgSuggestionValue;
            else tokens.push(option.dataset.pgSuggestionValue);
            input.value = [...new Set(tokens)].join(', ');
            closeSuggestions(input);
            input.focus();
        });
    }

    /// Parents and aliases are references to values that already exist in the
    /// app: taxonomy terms for parents, known spellings for aliases.
    function renderTokenCell(values, kind) {
        return renderPicker({
            key: kind,
            tokenKind: kind,
            values: values,
            optionKey: kind === 'alias' ? 'aliases' : 'parents',
            multiple: true,
            label: kind === 'alias' ? 'aliases' : 'parents'
        });
    }

    /// Year span a file update can match. A leftover prose string is not a range,
    /// so it is not shown as if a year could fall in it.
    function eraText(era) {
        if (!era || typeof era === 'string') return '';
        const spans = (era.ranges || []).map(range => {
            const start = range.start;
            if (start == null) return '';
            if (range.end == null) return start + '–present';
            return start === range.end ? String(start) : start + '–' + range.end;
        }).filter(Boolean);
        if (spans.length) return spans.join('; ');
        return era.label || '';
    }

    /// Places and countries arrive as {slug, name}. The name is what the user
    /// reads; a raw slug, a leftover prose location or a source URL is not shown.
    function geoNames(entries) {
        return (entries || [])
            .map(entry => entry && typeof entry === 'object' ? (entry.name || '') : String(entry || ''))
            .filter(Boolean)
            .join(', ');
    }

    function researchValues(research, key) {
        if (!research) return [];
        const value = research[key];
        if (Array.isArray(value)) {
            return value.map(entry => entry && typeof entry === 'object'
                ? (key === 'countries' ? entry.slug || entry.name || '' : entry.name || '')
                : String(entry || ''))
                .filter(Boolean);
        }
        const single = key === 'era' ? eraText(value) : value;
        return single ? [String(single)] : [];
    }

    /// Associations is edit-only. It contains only the editable research fields,
    /// using the existing vocabulary editor styling. Findings stay in the shipped
    /// catalog but are not rendered here.
    function renderResearch(item) {
        const research = item.research;
        const fields = [
            ['status', 'Status', 'statuses', false],
            ['labels', 'Label', 'labels', true],
            ['era', 'Era', 'eras', false],
            ['regionTokens', 'Region', 'regions', true],
            ['places', 'Places', 'places', true],
            ['countries', 'Countries', 'countries', true]
        ];
        return '<div class="pg-associations-editor-grid">' +
            fields.map(([key, label, optionKey, multiple]) =>
                '<div' + (multiple ? ' class="pg-field-wide"' : '') + '><label>' + label + '</label>' +
                renderPicker({
                    key: key, label: label, optionKey: optionKey, multiple: multiple,
                    research: true, values: researchValues(research, key)
                }) + '</div>').join('') +
            '</div>';
    }

    function renderTaxonomyRow(item) {
        const actions = '<div class="genre-intelligence-row-actions genre-intelligence-edit-only">' +
            '<button class="action-btn action-btn-sm" type="button" data-pg-edit-taxon="' + escapeAttribute(item.id) + '">Update</button>' +
            normalizeTaxonAction(item) +
            (item.editable === true
                ? '<button class="action-btn action-btn-sm btn-danger" type="button" data-pg-delete-taxon="' + escapeAttribute(item.id) + '">Delete</button>'
                : '') +
            '</div>';
        const kind = String(item.kind || 'genre').toLowerCase();
        const contextModifier = kind === 'context' ? ' genre-intelligence-badge-context' : '';
        const kindBadge = '<span class="view-only genre-intelligence-badge genre-intelligence-badge-kind' + contextModifier + '">' + escapeHtml(item.kind) + '</span>';
        const kindSelect = '<select class="pg-kind-select genre-intelligence-edit-only" data-pg-kind aria-label="Kind for ' + escapeAttribute(item.name) + '">' +
            ['genre', 'style', 'mood', 'context', 'scene', 'language'].map(option =>
                '<option value="' + option + '"' + (option === kind ? ' selected="selected"' : '') + '>' +
                option.charAt(0).toUpperCase() + option.slice(1) + '</option>').join('') +
            '</select>';
        return '<tr data-pg-taxon="' + escapeAttribute(item.id) + '"' + (isUniversal(item) ? ' class="genre-intelligence-row-universal"' : '') + '>' +
            '<td class="genre-intelligence-edit-only"><input type="checkbox" data-pg-select-taxon="' + escapeAttribute(item.id) + '" aria-label="Select ' + escapeAttribute(item.name) + '" /></td>' +
            '<td><button class="gi-term-name view-only" type="button" data-pg-edit-taxon="' + escapeAttribute(item.id) + '">' + escapeHtml(displaySpelling(item.name)) + '</button>' +
                '<input class="gi-original-name-input genre-intelligence-edit-only" data-pg-original-name value="' + escapeAttribute(item.name) + '" aria-label="Original name for ' + escapeAttribute(item.name) + '" />' +
                '<span class="gi-term-id">' + escapeHtml(item.id) + '</span>' +
                (item.contextOnly ? '<span class="gi-term-flag">context-only</span>' : '') + '</td>' +
            '<td>' + kindBadge + kindSelect + '</td>' +
            '<td>' + renderTokenCell(item.parentIds, 'parent') + '</td>' +
            '<td>' + renderTokenCell(item.aliases, 'alias') + '</td>' +
            '<td>' + renderRegionsCell(item) + '</td>' +
            '<td>' + renderOriginCell(item) + '</td>' +
            '<td class="genre-intelligence-edit-only">' + renderResearch(item) + '</td>' +
            '<td class="genre-intelligence-edit-only">' + actions + '</td>' +
            '</tr>';
    }

    function taxonomyOrigin(item) {
        const origin = String(item.origin || '').toLowerCase();
        return origin === 'core' || origin === 'researched' ? 'built-in' : 'custom';
    }

    function renderOriginCell(item) {
        const builtIn = taxonomyOrigin(item) === 'built-in';
        const label = builtIn ? 'In-built' : 'Custom';
        const modifier = builtIn ? 'built-in' : 'custom';
        return '<span class="genre-intelligence-badge genre-intelligence-badge-' + modifier + '">' + label + '</span>';
    }

    function renderTaxonomyPager(from, to, total) {
        const summary = byId('pgTaxonomyPagerSummary');
        if (summary) {
            summary.textContent = total === 0 ? '0 terms' : (from + '–' + to + ' of ' + total);
        }

        const pageCount = Math.max(1, Math.ceil(total / taxonomyPage.size));
        const position = byId('pgTaxonomyPagerPosition');
        if (position) {
            position.textContent = 'Page ' + taxonomyPage.number + ' of ' + pageCount;
        }

        const previous = byId('pgTaxonomyPrev');
        const next = byId('pgTaxonomyNext');
        if (previous) previous.disabled = taxonomyPage.number <= 1;
        if (next) next.disabled = taxonomyPage.number >= pageCount;
    }

    /// One cell listing every region a term is filed under, or "Global" when it is
    /// filed under none. A term in two regions is named twice in the same cell and
    /// still occupies exactly one row of the taxonomy.
    function renderRegionsCell(item) {
        const regions = Array.isArray(item.regions) ? item.regions : [];
        if (!regions.length) {
            return '<span class="genre-intelligence-badge genre-intelligence-badge-global">Global</span>';
        }
        return regions
            .map(slug => '<span class="genre-intelligence-badge genre-intelligence-badge-region">' +
                escapeHtml(regionName(slug)) + '</span>')
            .join(' ');
    }

    function fillTaxonForm(taxon) {
        byId('pgTaxonId').value = taxon.id || '';
        byId('pgTaxonId').readOnly = true;
        byId('pgTaxonName').value = taxon.name || '';
        byId('pgTaxonKind').value = String(taxon.kind || 'genre').toLowerCase();
        syncParentFieldVisibility();
        byId('pgTaxonParents').value = (taxon.parentIds || []).join(', ');
        byId('pgTaxonAliases').value = (taxon.aliases || []).join(', ');
        fillTaxonRegions(taxon.regions);
        document.querySelectorAll('[data-pg-region-option]').forEach(option => {
            option.disabled = taxon.builtIn === true;
        });
        const form = byId('pgTaxonForm');
        if (form) form.dataset.pgExistingTaxon = taxon.id;
        const details = form?.closest('details');
        if (details) details.open = true;
        byId('pgTaxonName')?.focus();
    }

    function resetTaxonForm() {
        byId('pgTaxonForm')?.reset();
        state.reviewEditor = null;
        const cancel = byId('pgReviewEditorCancel');
        if (cancel) cancel.hidden = true;
        delete byId('pgTaxonForm')?.dataset.pgExistingTaxon;
        byId('pgTaxonId').readOnly = false;
        document.querySelectorAll('[data-pg-region-option]').forEach(option => {
            option.disabled = false;
        });
        byId('pgTaxonKind').value = 'genre';
        syncParentFieldVisibility();
        fillTaxonRegions([]);
    }

    /// Parent IDs are a Style-only field. The input stays in the DOM so editing
    /// an existing term never drops parents that were already stored; it is only
    /// hidden for the other Kinds.
    function syncParentFieldVisibility() {
        const group = byId('pgTaxonParentsGroup');
        const kind = byId('pgTaxonKind');
        if (group && kind) {
            group.hidden = String(kind.value || '').toLowerCase() !== 'style';
        }
        // The form grid follows the number of visible fields: five with Parent
        // IDs, four without, using the same column sizing as the sections above.
        const form = byId('pgTaxonForm');
        if (form && group) {
            form.dataset.pgColumns = group.hidden ? '4' : '5';
        }
        if (group?.hidden) closeSuggestions(byId('pgTaxonParents'));
    }

    /// One Style Construction decision is one answer to "what does this value in
    /// this file field mean?". The transport shape is fixed by /decisions; the old
    /// mapping and rule payloads are not accepted by it.
    function bindDecisions() {
        byId('pgDecisionReset')?.addEventListener('click', resetDecisionForm);
        byId('pgDecisionAction')?.addEventListener('change', syncDecisionTargetRequirement);
        byId('pgDecisionOrigin')?.addEventListener('change', event => {
            byId('pgDecisionPriority').value = event.target.value === 'rule' ? '1000' : '100';
        });
        byId('pgDecisionForm')?.addEventListener('submit', async event => {
            event.preventDefault();
            const sourceValue = String(byId('pgDecisionValue').value || '').trim();
            if (!sourceValue) {
                setStatus('Value found is required.', 'error');
                return;
            }
            const action = toInt(byId('pgDecisionAction').value, 0);
            const target = byId('pgDecisionTarget').value;
            if (action === 0 && !target) {
                setStatus('Choose a target term for “Use as target term”.', 'error');
                byId('pgDecisionTarget')?.focus();
                return;
            }
            const payload = {
                id: Number(byId('pgDecisionId').value) || 0,
                sourceValue: sourceValue,
                inputField: nullableText(byId('pgDecisionInputField').value),
                targetTaxonId: action === 0 ? target : null,
                action: action,
                origin: byId('pgDecisionOrigin').value === 'rule' ? 'rule' : 'mapping',
                priority: toInt(byId('pgDecisionPriority').value, 100),
                enabled: byId('pgDecisionEnabled').checked
            };

            try {
                await requestJson(apiBase + '/decisions', { method: 'POST', body: JSON.stringify(payload) });
                resetDecisionForm();
                await reloadDecisions();
                setStatus('Style Construction decision saved.', 'success');
            } catch (error) {
                setStatus(error.message, 'error');
            }
        });

        byId('pgDecisionsBody')?.addEventListener('click', async event => {
            const edit = event.target.closest('[data-pg-edit-decision]');
            if (edit) {
                const item = state.decisions.find(decision =>
                    String(decision.id) === edit.dataset.pgEditDecision);
                if (item) fillDecisionForm(item);
                return;
            }

            const remove = event.target.closest('[data-pg-delete-decision]');
            if (!remove) return;
            const id = Number(remove.dataset.pgDeleteDecision);
            if (!id || !await confirmAction(
                'Delete this Style Construction decision?',
                'Delete decision?')) return;
            try {
                await requestJson(apiBase + '/decisions/' + id, { method: 'DELETE' });
                await reloadDecisions();
                setStatus('Style Construction decision deleted.', 'success');
            } catch (error) {
                setStatus(error.message, 'error');
            }
        });
    }

    /// Only "Use as target term" needs a target. The other three decisions are
    /// complete without one, so the field is required conditionally.
    function syncDecisionTargetRequirement() {
        const target = byId('pgDecisionTarget');
        if (!target) return;
        const needed = toInt(byId('pgDecisionAction')?.value, 0) === 0;
        target.required = needed;
        target.closest?.('.form-group')?.classList?.toggle?.('gi-decision-target-optional', !needed);
    }

    async function reloadDecisions() {
        state.decisions = await requestJson(apiBase + '/decisions');
        renderDecisions();
    }

    function renderDecisions() {
        const body = byId('pgDecisionsBody');
        if (!body) return;
        if (!state.decisions.length) {
            body.innerHTML = '<tr><td colspan="8" class="text-muted">No decisions yet.</td></tr>';
            return;
        }

        body.innerHTML = state.decisions.map(item =>
            '<tr>' +
            '<td><strong>' + escapeHtml(item.sourceValue) + '</strong></td>' +
            '<td>' + formatInputField(item.inputField) + '</td>' +
            '<td>' + escapeHtml(formatDecisionAction(item.action)) + '</td>' +
            '<td>' + formatDecisionTarget(item) + '</td>' +
            '<td>' + (item.origin === 'rule' ? 'Override' : 'Interpretation') + '</td>' +
            '<td>' + escapeHtml(String(item.priority)) + '</td>' +
            '<td><span class="' + (item.enabled ? 'text-success' : '') + '">' + (item.enabled ? 'Enabled' : 'Disabled') + '</span></td>' +
            '<td class="genre-intelligence-edit-only"><div class="genre-intelligence-row-actions">' +
            '<button class="action-btn action-btn-sm" type="button" data-pg-edit-decision="' + escapeAttribute(item.id) + '">Edit</button>' +
            '<button class="action-btn action-btn-sm btn-danger" type="button" data-pg-delete-decision="' + escapeAttribute(item.id) + '">Delete</button>' +
            '</div></td></tr>'
        ).join('');
    }

    function fillDecisionForm(item) {
        byId('pgDecisionId').value = item.id || 0;
        byId('pgDecisionValue').value = item.sourceValue || '';
        byId('pgDecisionInputField').value = item.inputField || '';
        byId('pgDecisionAction').value = String(normalizeDecisionActionValue(item.action));
        populateTaxonSelects();
        byId('pgDecisionTarget').value = item.targetTaxonId || '';
        byId('pgDecisionOrigin').value = item.origin === 'rule' ? 'rule' : 'mapping';
        byId('pgDecisionPriority').value = item.priority ?? 100;
        byId('pgDecisionEnabled').checked = item.enabled !== false;
        syncDecisionTargetRequirement();
        byId('pgDecisionValue').focus();
    }

    function resetDecisionForm() {
        byId('pgDecisionForm')?.reset();
        byId('pgDecisionId').value = 0;
        byId('pgDecisionPriority').value = 100;
        byId('pgDecisionAction').value = '0';
        byId('pgDecisionOrigin').value = 'mapping';
        byId('pgDecisionEnabled').checked = true;
        syncDecisionTargetRequirement();
    }

    /// The decision target picker holds the whole taxonomy. Building thousands of
    /// options on page load delayed the vocabulary table, so it is filled the
    /// first time a user opens it.
    function scheduleTaxonSelects() {
        const select = byId('pgDecisionTarget');
        if (!select || select.dataset.pgTaxonsReady === 'true') return;
        const fill = () => {
            if (!state.taxonomy.length) return;
            populateTaxonSelects();
            select.dataset.pgTaxonsReady = 'true';
        };
        select.addEventListener('focus', fill, { once: true });
        select.addEventListener('click', fill, { once: true });
    }

    function populateTaxonSelects() {
        const grouped = new Map();
        state.taxonomy.forEach(item => {
            const key = String(item.kind || 'other');
            if (!grouped.has(key)) grouped.set(key, []);
            grouped.get(key).push(item);
        });

        const html = ['genre', 'style', 'context', 'scene', 'language']
            .filter(kind => grouped.has(kind))
            .map(kind => {
                const options = grouped.get(kind)
                    .slice()
                    .sort((a, b) => String(a.name).localeCompare(String(b.name)))
                    .map(item =>
                        '<option value="' + escapeAttribute(item.id) + '">' +
                        escapeHtml(item.name) + ' · ' + escapeHtml(item.id) +
                        '</option>')
                    .join('');
                return '<optgroup label="' + capitalize(kind) + '">' + options + '</optgroup>';
            }).join('');

        const select = byId('pgDecisionTarget');
        if (!select) return;
        const previous = select.value;
        select.innerHTML = html;
        if (previous && state.taxonomy.some(item => item.id === previous)) {
            select.value = previous;
        }
    }

    function setVocabularyEditing(on) {
        const page = byId('personalGenrePage');
        const tools = byId('pgVocabularyEditTools');
        const button = byId('pgVocabularyEdit');
        page?.classList.toggle('pg-editing', on);
        if (tools) tools.hidden = !on;
        // The Edit button and the editing tools both live inside the collapsed
        // custom-taxon panel, so entering edit mode opens it.
        const details = byId('pgTaxonDetails');
        if (details && on) details.open = true;
        if (button) {
            button.textContent = on ? 'Done' : 'Edit';
            button.setAttribute('aria-pressed', on ? 'true' : 'false');
        }
        renderCompositeReview();
    }

    function draftFor(id) {
        state.termEdits = state.termEdits || [];
        let edit = state.termEdits.find(item => item.taxonId === id);
        if (!edit) {
            const taxon = state.taxonomy.find(item => item.id === id) || {};
            edit = {
                taxonId: id,
                originalName: taxon.name,
                aliases: [...(taxon.aliases || [])],
                parentIds: [...(taxon.parentIds || [])]
            };
            state.termEdits.push(edit);
        }
        edit.aliases = edit.aliases || [];
        edit.parentIds = edit.parentIds || [];
        return edit;
    }

    async function saveVocabularyEdits() {
        // The change handler captures a row as soon as it is edited. Sweep any row
        // still marked dirty so a toolbar save cannot race with that handler.
        document.querySelectorAll('#pgTaxonomyBody [data-pg-taxon][data-pg-edited="true"]').forEach(row => {
            syncRowEdit(row);
            if (row.dataset) delete row.dataset.pgEdited;
        });
        await requestJson(apiBase + '/settings', {
            method: 'POST',
            body: JSON.stringify({
                termEdits: state.termEdits || [],
                spellingConventions: state.spellingConventions || [],
                expectedRevision: state.settings?.revision || null
            })
        });
        await loadAll();
        updateSelectedCount();
        setStatus('Vocabulary edits saved.', 'success');
    }

    function bindVocabularyEdit() {
        byId('pgVocabularyEdit')?.addEventListener('click', () => {
            const on = !byId('personalGenrePage')?.classList.contains('pg-editing');
            setVocabularyEditing(on);
            if (on) {
                Promise.all([ensureResearch(), ensureVocabularyOptions()])
                    .then(() => renderTaxonomy())
                    .catch(error => setStatus(error.message || 'Could not load the vocabulary options.', 'error'));
            }
        });
        byId('pgVocabularySave')?.addEventListener('click', () => saveVocabularyEdits().catch(error => setStatus(error.message, 'error')));
    }

    function handleVocabularyTokenClick(event) {
        const row = event.target.closest?.('[data-pg-taxon]');
        if (!row || !byId('personalGenrePage')?.classList.contains('pg-editing')) return false;
        const edit = draftFor(row.dataset.pgTaxon);
        const make = event.target.closest('[data-pg-make-original]');
        if (make) {
            const alias = make.dataset.pgMakeOriginal;
            // A promoted alias must not also belong to a different term. The
            // catalog refuses the rename too, but the row editor explains it.
            const key = alias.toLowerCase().replace(/[^0-9a-z]/g, '');
            const owner = state.taxonomy.find(item =>
                item.id !== row.dataset.pgTaxon &&
                [item.name, item.id].concat(item.aliases || []).some(value =>
                    String(value || '').toLowerCase().replace(/[^0-9a-z]/g, '') === key));
            if (owner) {
                setStatus('"' + alias + '" already belongs to ' + owner.name + '. Merge the terms instead.', 'error');
                return true;
            }
            edit.aliases = edit.aliases.filter(item => item.toLowerCase() !== alias.toLowerCase());
            if (edit.originalName && edit.originalName.toLowerCase() !== alias.toLowerCase()) {
                edit.aliases.unshift(edit.originalName);
            }
            edit.originalName = alias;
            saveVocabularyEdits().catch(error => setStatus(error.message, 'error'));
            return true;
        }
        const remove = event.target.closest('[data-pg-remove-token]');
        if (remove) {
            const token = remove.dataset.pgToken;
            const list = remove.dataset.pgRemoveToken === 'alias' ? 'aliases' : 'parentIds';
            edit[list] = edit[list].filter(item => item.toLowerCase() !== token.toLowerCase());
            saveVocabularyEdits().catch(error => setStatus(error.message, 'error'));
            return true;
        }
        const add = event.target.closest('[data-pg-add-token]');
        if (add) {
            const input = row.querySelector('[data-pg-add="' + add.dataset.pgAddToken + '"]');
            const value = input?.value.trim();
            if (!value) return false;
            const list = add.dataset.pgAddToken === 'alias' ? 'aliases' : 'parentIds';
            if (!edit[list].some(item => item.toLowerCase() === value.toLowerCase())) {
                edit[list].push(value);
            }
            saveVocabularyEdits().catch(error => setStatus(error.message, 'error'));
            return true;
        }
        return false;
    }

    function bindVocabularyMerge() {
        byId('pgMergeSelected')?.addEventListener('click', () => {
            const selected = [...document.querySelectorAll('[data-pg-select-taxon]:checked')].map(input => input.dataset.pgSelectTaxon);
            if (selected.length < 2) {
                setStatus('Select two terms to merge.', 'error');
                return;
            }
            const target = draftFor(selected[0]);
            const source = draftFor(selected[1]);
            source.mergedInto = target.taxonId;
            saveVocabularyEdits().catch(error => setStatus(error.message, 'error'));
        });
        byId('pgSplitSelected')?.addEventListener('click', async () => {
            const selected = document.querySelector('[data-pg-select-taxon]:checked')?.dataset.pgSelectTaxon;
            const name = window.prompt('Name of the new term');
            if (!selected || !name) return;
            const source = state.taxonomy.find(item => item.id === selected);
            try {
                await requestJson(apiBase + '/taxonomy/custom', {
                    method: 'POST',
                    body: JSON.stringify({
                        id: name.toLowerCase().replace(/[^0-9a-z]+/g, '-').replace(/^-|-$/g, ''),
                        name,
                        kind: source?.kind || 'style',
                        parentIds: source?.parentIds || []
                    })
                });
                await loadAll();
                setStatus('Split created ' + name + ' as its own term.', 'success');
            } catch (error) {
                setStatus(error.message, 'error');
            }
        });
    }

    function bindPortability() {
        byId('pgExportButton')?.addEventListener('click', async () => {
            try {
                const payload = await requestJson(apiBase + '/configuration/export');
                const blob = new Blob([JSON.stringify(payload, null, 2)], { type: 'application/json' });
                const url = URL.createObjectURL(blob);
                const link = document.createElement('a');
                const date = new Date().toISOString().slice(0, 10);
                link.href = url;
                link.download = 'deezspotag-personal-genre-' + date + '.json';
                document.body.appendChild(link);
                link.click();
                link.remove();
                URL.revokeObjectURL(url);
                setStatus('Personal Genre configuration exported.', 'success');
            } catch (error) {
                setStatus(error.message, 'error');
            }
        });

        byId('pgImportButton')?.addEventListener('click', async () => {
            const file = byId('pgImportFile')?.files?.[0];
            if (!file) {
                setStatus('Choose a Personal Genre JSON file first.', 'error');
                return;
            }

            try {
                const text = await file.text();
                const payload = JSON.parse(text);
                const result = await requestJson(apiBase + '/configuration/import', {
                    method: 'POST',
                    body: JSON.stringify(payload)
                });
                await loadAll();
                setStatus(
                    'Import complete · ' + result.customTaxaImported + ' custom taxa · ' +
                    result.mappingsImported + ' mappings · ' +
                    result.rulesImported + ' rules · ' +
                    result.duplicatesSkipped + ' duplicates skipped' +
                    (result.lockRowsSkipped ? ' · ' + result.lockRowsSkipped + ' locks skipped (different or missing library data)' : ''),
                    'success');
            } catch (error) {
                setStatus(error.message || 'Import failed.', 'error');
            }
        });
    }

    async function requestJson(url, options = {}) {
        const headers = new Headers(options.headers || {});
        if (options.body != null && !headers.has('Content-Type')) {
            headers.set('Content-Type', 'application/json');
        }

        const response = await fetch(url, {
            ...options,
            headers: headers,
            credentials: 'same-origin',
            cache: 'no-store'
        });

        if (response.status === 204) return null;
        const text = await response.text();
        let payload = null;
        if (text) {
            try { payload = JSON.parse(text); } catch { payload = text; }
        }

        if (!response.ok) {
            const message = payload && typeof payload === 'object'
                ? payload.error || payload.message
                : null;
            throw new Error(message || 'Request failed (' + response.status + ').');
        }

        return payload;
    }

    /// Action is an int on the wire: 0 Map, 1 ContextOnly, 2 Ignore, 3 Ambiguous.
    /// Older string spellings from legacy imports are still understood on read.
    function normalizeDecisionActionValue(value) {
        if (typeof value === 'number') return value;
        switch (String(value || '').toLowerCase().replaceAll('_', '')) {
            case 'contextonly': return 1;
            case 'ignore': return 2;
            case 'ambiguous': return 3;
            case 'map': return 0;
            default: return toInt(value, 0);
        }
    }

    function formatDecisionAction(value) {
        switch (normalizeDecisionActionValue(value)) {
            case 1: return 'Context only';
            case 2: return 'Ignore';
            case 3: return 'Ambiguous';
            default: return 'Use as target term';
        }
    }

    function formatDecisionTarget(item) {
        if (normalizeDecisionActionValue(item.action) !== 0) {
            return '<span class="text-muted">Not used</span>';
        }
        return formatTaxon(item.targetTaxonId);
    }

    function formatTaxon(id) {
        const taxon = state.taxonomy.find(item => item.id === id);
        if (!taxon) return '<span class="text-muted">' + escapeHtml(id || 'Unknown') + '</span>';
        return escapeHtml(taxon.name) + ' <span class="text-muted">(' + escapeHtml(taxon.kind) + ')</span>';
    }

    function setStatus(message, kind = '') {
        const element = byId('pgStatus');
        if (!element) return;
        element.textContent = message || '';
        element.classList.toggle('text-danger', kind === 'error');
        element.classList.toggle('text-muted', kind === '');
        element.classList.toggle('text-success', kind === 'success');
    }

    async function confirmAction(message, title) {
        const appConfirm = globalThis.DeezSpoTag?.ui?.confirm;
        if (typeof appConfirm !== 'function') {
            setStatus('The app confirmation dialog is unavailable. Reload the page and try again.', 'error');
            return false;
        }

        return await appConfirm(message, {
            title,
            okText: 'Delete',
            cancelText: 'Cancel'
        });
    }

    function splitCsv(value) {
        const values = String(value || '').split(',').map(item => item.trim()).filter(Boolean);
        return values.filter((item, index, array) =>
            array.findIndex(candidate => candidate.toLowerCase() === item.toLowerCase()) === index);
    }

    function formatInputField(value) {
        return value
            ? escapeHtml(capitalize(String(value)))
            : '<span class="text-muted">Any field</span>';
    }

    function nullableText(value) {
        const text = String(value || '').trim();
        return text || null;
    }

    function kindToNumber(kind) {
        switch (String(kind || '').toLowerCase()) {
            case 'genre': return 0;
            case 'style': return 1;
            case 'substyle': return 2;
            case 'context': return 3;
            case 'scene': return 4;
            case 'language': return 5;
            default: return 0;
        }
    }

    function toInt(value, fallback) {
        const parsed = Number.parseInt(value, 10);
        return Number.isFinite(parsed) ? parsed : fallback;
    }

    function capitalize(value) {
        const text = String(value || '');
        return text ? text[0].toUpperCase() + text.slice(1) : text;
    }

    function escapeHtml(value) {
        return String(value ?? '')
            .replace(/&/g, '&amp;')
            .replace(/</g, '&lt;')
            .replace(/>/g, '&gt;')
            .replace(/"/g, '&quot;')
            .replace(/'/g, '&#39;');
    }

    function escapeAttribute(value) {
        return escapeHtml(value);
    }
})();
