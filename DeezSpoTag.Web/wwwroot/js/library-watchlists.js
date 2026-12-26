// Extracted from library.js: watchlist and playlist feature module

// library.js already owns the global escapeHtml. Only provide the fallback when this module
// runs without it (for example a standalone test harness), so the page never has two
// competing global declarations.
if (typeof globalThis.escapeHtml !== 'function') {
    globalThis.escapeHtml = function (text) {
        const shared = globalThis.DeezSpoTagLibraryPageCommon?.escapeHtml;
        if (typeof shared === 'function') {
            return shared(text);
        }

        if (text === null || text === undefined) {
            return '';
        }

        return String(text)
            .replaceAll('&', '&amp;')
            .replaceAll('<', '&lt;')
            .replaceAll('>', '&gt;')
            .replaceAll('"', '&quot;')
            .replaceAll("'", '&#39;');
    };
}

// Provider ids come from remote services, so they may contain quotes or brackets that would
// break an attribute selector. CSS.escape is the correct escaper when the browser has it.
function escapeSelectorValue(value) {
    const text = String(value ?? '');
    if (typeof globalThis.CSS?.escape === 'function') {
        return globalThis.CSS.escape(text);
    }

    return text.replace(/["\\\]]/g, '\\$&');
}

/// Every line the watchlist header shows about worker and queue health, from the
/// watch-runtime payload. Worker lifecycle state is reported as its own fact: a
/// failed or retrying worker is never dressed up as an ordinary idle worker, and
/// a legacy record without worker state stays "unknown" instead of healthy.
/// The returned strings are raw text; the caller escapes them once, together.
function buildWatchlistRuntimeHealthSummary(runtime) {
    const parts = [];
    if (!runtime) {
        parts.push('Watchlist runtime telemetry unavailable');
        return parts;
    }

    // `runtime` can be absent (the fetch above resolves to null on failure), so
    // every access here stays optional-chained exactly like the call site.
    const runtimeHealth = runtime?.runtime || {};
    const claimHealth = runtime?.claims || {};
    const syncJobHealth = runtime?.targetSyncJobs || {};
    if (runtime?.queueStatusAvailable === false) {
        parts.push('Queue status unavailable; showing persisted counts');
    }
    const workerState = String(runtimeHealth.workerState || '').trim().toLowerCase();
    if (workerState === 'failed') {
        parts.push(`Watchlist worker failed${runtimeHealth.workerFailureStage ? ` (${runtimeHealth.workerFailureStage})` : ''}`);
        if (runtimeHealth.workerLastError) {
            parts.push(runtimeHealth.workerLastError);
        }
    } else if (workerState === 'retrying') {
        parts.push(`Watchlist worker retrying after failure${runtimeHealth.workerFailureStage ? ` (${runtimeHealth.workerFailureStage})` : ''}`);
        if (runtimeHealth.workerLastError) {
            parts.push(runtimeHealth.workerLastError);
        }
        if (runtimeHealth.workerNextRetryUtc) {
            parts.push(`next retry ${formatRelativeTime(runtimeHealth.workerNextRetryUtc)}`);
        }
    } else if (workerState === 'stopped') {
        parts.push('Watchlist worker stopped');
    } else if (runtimeHealth.isRunning) {
        parts.push('Watchlist cycle running');
    } else if (runtimeHealth.lastCycleCompletedUtc) {
        parts.push(`Last cycle ${formatRelativeTime(runtimeHealth.lastCycleCompletedUtc)}`);
    } else {
        parts.push('Watchlist worker has not completed a cycle yet');
    }
    if (runtimeHealth.triggerPending) {
        parts.push('trigger queued');
    }
    if (Number(runtimeHealth.pendingReconciliationRequests || 0) > 0) {
        parts.push(`${runtimeHealth.pendingReconciliationRequests} reconciliation request(s)`);
    }
    if (runtimeHealth.lastAdmissionBlockReason) {
        parts.push(`Last admission check: ${runtimeHealth.lastAdmissionBlockReason}`);
    }
    if (Number(runtimeHealth.lastRecoveredClaimCount || 0) > 0) {
        parts.push(`recovered ${runtimeHealth.lastRecoveredClaimCount} stale claim(s)`);
    }
    // Platform-level snapshot progress: one compact line per platform instead of an activity
    // message per playlist. Per-playlist detail stays on each card and in watchlist history.
    const platformProgress = Array.isArray(runtime?.platforms) ? runtime.platforms : [];
    platformProgress.forEach(platform => {
        if (!platform) {
            return;
        }
        const label = String(platform.label || platform.source || '').trim();
        const summary = String(platform.summary || '').trim()
            .replace(/\b(\d+) prepared\b/g, '$1 snapshots prepared');
        if (!label) {
            return;
        }
        const phase = runtimeHealth.isRunning && !platform.completedUtc ? 'current check' : 'last check';
        parts.push(summary ? `${label} (${phase}) · ${summary}` : `${label} (${phase})`);
    });
    if (Number(claimHealth.orphanedPending || 0) > 0) {
        parts.push(`${claimHealth.orphanedPending} orphaned pending claim(s)`);
    }
    const targetSyncWork = Number(syncJobHealth.due || 0)
        + Number(syncJobHealth.processing || 0)
        + Number(syncJobHealth.retryWaiting || 0)
        + Number(syncJobHealth.repairRequired || 0)
        + Number(syncJobHealth.blocked || 0)
        + Number(syncJobHealth.waitingForSnapshot || 0);
    if (targetSyncWork > 0) {
        parts.push(`${targetSyncWork} target sync request(s)`);
    }
    if (Number(syncJobHealth.expiredProcessing || 0) > 0) {
        parts.push(`${syncJobHealth.expiredProcessing} target sync request(s) awaiting retry after an expired lease`);
    }
    if (Number(syncJobHealth.repairRequired || 0) > 0) {
        parts.push(`${syncJobHealth.repairRequired} target sync request(s) awaiting retry`);
    }
    if (Number(syncJobHealth.blocked || 0) > 0) {
        parts.push(`${syncJobHealth.blocked} blocked target sync request(s)`);
    }
    if (Number(syncJobHealth.waitingForSnapshot || 0) > 0) {
        parts.push(`${syncJobHealth.waitingForSnapshot} target sync request(s) waiting for the next snapshot`);
    }
    if (syncJobHealth.oldestPendingUtc) {
        parts.push(`oldest target sync request ${formatRelativeTime(syncJobHealth.oldestPendingUtc)}`);
    }
    if (syncJobHealth.lastError) {
        parts.push(`Last target sync result: ${syncJobHealth.lastError}`);
    }
    const presentation = runtime?.presentation || {};
    const presentationParts = [
        [presentation.review, 'review'],
        [presentation.missing, 'missing'],
        [presentation.mappingRetry, 'unmapped'],
        [presentation.blocked, 'blocked'],
        [presentation.failed, 'failed'],
        [presentation.queued, 'queued'],
        [presentation.downloading, 'downloading']
    ];
    presentationParts.forEach(([count, label]) => {
        if (Number(count || 0) > 0) {
            parts.push(`${count} ${label}`);
        }
    });
    // Every part is escaped here, once. Callers insert the joined summary as-is.
    return parts.map(part => escapeHtml(part));
}

function emitActivitiesLiveUpdate(source, context = {}) {
    if (typeof globalThis.dispatchEvent !== 'function') {
        return;
    }

    globalThis.dispatchEvent(new CustomEvent('deezspotag:activities-live-update', {
        detail: {
            source: String(source || 'watchlist'),
            ...context
        }
    }));
}

function normalizeWatchlistHistoryEntries(historyRaw) {
    if (Array.isArray(historyRaw)) {
        return historyRaw;
    }

    if (historyRaw && Array.isArray(historyRaw.entries)) {
        return historyRaw.entries;
    }

    return [];
}

async function confirmWithAppUi(message, options = {}) {
    if (typeof globalThis.DeezSpoTag?.ui?.showModal !== 'function') {
        showToast('Confirmation modal is unavailable right now.', true);
        return false;
    }

    const result = await globalThis.DeezSpoTag.ui.showModal({
        title: options.title || 'Confirm',
        message,
        buttons: [
            { label: options.cancelText || 'Cancel', value: false },
            { label: options.okText || 'OK', value: true, primary: true }
        ]
    });
    return result?.value === true;
}

// Runs one button action at a time. The button is disabled for the whole request so a second
// click cannot start a duplicate mutation, and it is always re-enabled when the request settles.
async function runButtonAction(button, action) {
    if (!button || button.disabled === true) {
        return undefined;
    }

    button.disabled = true;
    try {
        return await action();
    } finally {
        button.disabled = false;
    }
}

// A refresh after a successful mutation is not part of that mutation. Its failure is logged
// and never rethrown into the mutation's error path, where it would be reported as "failed"
// even though the server already applied the change.
async function refreshAfterSuccessfulAction(refresh, label = 'view') {
    try {
        await refresh();
        return true;
    } catch (error) {
        console.warn(`Post-action ${label} refresh failed.`, error);
        return false;
    }
}

const WATCHLIST_HISTORY_PAGE_SIZE = 200;
const WATCHLIST_HISTORY_MAX_PAGES = 5;
let watchlistLoadPromise = null;
let watchlistRefreshQueued = false;
let watchlistAbortController = null;

if (typeof globalThis.addEventListener === 'function') {
    globalThis.addEventListener('pagehide', () => {
        watchlistAbortController?.abort();
    });
}

function isArtistWatchlistPaneActiveForRefresh() {
    const watchlistPane = document.getElementById('watchlist-content');
    const artistPane = document.getElementById('watchlist-artists-content');
    return Boolean(
        artistPane
        && (artistPane.classList.contains('active') || artistPane.classList.contains('show'))
        && (!watchlistPane || watchlistPane.classList.contains('active') || watchlistPane.classList.contains('show')));
}

function loadWatchlist() {
    if (watchlistLoadPromise) {
        watchlistRefreshQueued = true;
        return watchlistLoadPromise;
    }

    watchlistAbortController = new AbortController();
    const signal = watchlistAbortController.signal;
    watchlistLoadPromise = loadWatchlistCore(signal).finally(() => {
        watchlistLoadPromise = null;
        watchlistAbortController = null;
        if (watchlistRefreshQueued) {
            watchlistRefreshQueued = false;
            const container = document.getElementById('watchlistContainer');
            if (container && isArtistWatchlistPaneActiveForRefresh()) {
                void loadWatchlist();
            } else if (container) {
                container.dataset.stale = 'true';
            }
        }
    });
    return watchlistLoadPromise;
}

// The history endpoint caps a page at 200 rows. Asking for 500 silently returned 200, so the
// per-artist "detected" count only ever saw the newest slice of history.
async function loadWatchlistDetectionHistory(signal) {
    const entries = [];
    let total = null;
    for (let page = 0; page < WATCHLIST_HISTORY_MAX_PAGES; page++) {
        const offset = page * WATCHLIST_HISTORY_PAGE_SIZE;
        const payload = await fetchJson(
            `/api/history/watchlist?limit=${WATCHLIST_HISTORY_PAGE_SIZE}&offset=${offset}`,
            { signal });
        const pageEntries = normalizeWatchlistHistoryEntries(payload);
        entries.push(...pageEntries);
        const reportedTotal = Number(payload?.total);
        if (Number.isFinite(reportedTotal)) {
            total = reportedTotal;
        }
        if (pageEntries.length < WATCHLIST_HISTORY_PAGE_SIZE
            || (total !== null && entries.length >= total)) {
            return { entries, truncated: false };
        }
    }
    return { entries, truncated: total === null || entries.length < total };
}

function countDetectedByItemKey(historyEntries) {
    const detectedByItemKey = {};
    for (const entry of Array.isArray(historyEntries) ? historyEntries : []) {
        if (String(entry?.watchType || '').trim().toLowerCase() !== 'artist' || !entry.itemKey) {
            continue;
        }
        // History also stores failures and skips; only a queued album was a detection.
        if (String(entry.status || '').trim().toLowerCase() !== 'queued') {
            continue;
        }
        const key = String(entry.itemKey).toLowerCase();
        detectedByItemKey[key] = (detectedByItemKey[key] || 0) + 1;
    }
    return detectedByItemKey;
}

async function loadWatchlistCore(signal) {
    const container = document.getElementById('watchlistContainer');
    if (!container) {
        return;
    }
    container.dataset.loadState = 'loading';
    try {
        if (!Array.isArray(libraryState.folders) || !libraryState.folders.length) {
            try {
                const folders = await fetchJson('/api/library/folders?downloadOnly=true&contentType=music', { signal });
                libraryState.folders = Array.isArray(folders)
                    ? folders.map(normalizeFolderConversionState)
                    : [];
            } catch {
                libraryState.folders = [];
            }
        }
        const [items, history] = await Promise.all([
            fetchJson('/api/library/watchlist', { signal }),
            loadWatchlistDetectionHistory(signal).catch(() => ({ entries: [], truncated: false }))
        ]);
        if (signal.aborted) {
            return;
        }

        if (!Array.isArray(items) || items.length === 0) {
            container.innerHTML = '<div class="watchlist-empty-state">No monitored artists yet.</div>';
            container.dataset.loadState = 'ready';
            container.dataset.stale = 'false';
            return;
        }

        const detectedByItemKey = countDetectedByItemKey(history.entries);

        container.innerHTML = items.map((item, index) => {
            const cover = item.artistImagePath
                ? appendCacheKey(`/api/library/image?path=${encodeURIComponent(item.artistImagePath)}&size=300`)
                : '';
            const artContent = cover
                ? `<img src="${escapeHtml(cover)}" alt="${escapeHtml(item.artistName)}" loading="lazy" decoding="async" />`
                : `<div class="watchlist-card-art-placeholder"><i class="fa-solid fa-music"></i></div>`;

            const badges = [
                item.spotifyId ? `<span class="watchlist-card-badge" title="Spotify"><i class="fab fa-spotify"></i></span>` : '',
                item.deezerId ? `<span class="watchlist-card-badge" title="Deezer"><i class="fa-solid fa-music"></i></span>` : '',
                item.appleId ? `<span class="watchlist-card-badge" title="Apple Music"><i class="fab fa-apple"></i></span>` : '',
                item.qobuzId ? `<span class="watchlist-card-badge" title="Qobuz"><i class="fa-solid fa-compact-disc"></i></span>` : '',
                item.tidalId ? `<span class="watchlist-card-badge" title="Tidal"><span class="watchlist-card-badge-icon watchlist-card-badge-icon--tidal" aria-hidden="true"></span></span>` : ''
            ].filter(Boolean).join('');

            const detectedCount = detectedByItemKey[`artist:${item.artistId}`] || 0;
            const detectedLabel = detectedCount > 0
                ? `${detectedCount}${history.truncated ? '+' : ''} detected`
                : '';
            const lastChecked = formatRelativeTime(item.lastCheckedUtc);
            const statsHtml = [
                detectedLabel ? `<span class="watchlist-card-stat">${detectedLabel}</span>` : '',
                lastChecked ? `<span class="watchlist-card-stat">Checked ${lastChecked}</span>` : ''
            ].filter(Boolean).join('');

            const deezerId = item.deezerId || '';
            const spotifyId = item.spotifyId || '';
            const menuId = `artist-watchlist-menu-${index}`;

            return `<div class="watchlist-artist-card">
                <button class="watchlist-card-art" type="button"
                    data-watchlist-open="${escapeHtml(String(item.artistId || ''))}"
                    data-watchlist-deezer="${escapeHtml(deezerId)}"
                    data-watchlist-spotify="${escapeHtml(spotifyId)}">
                    ${artContent}
                    ${badges ? `<div class="watchlist-card-badges">${badges}</div>` : ''}
                    ${statsHtml ? `<div class="watchlist-card-stats">${statsHtml}</div>` : ''}
                </button>
                <div class="watchlist-action-menu watchlist-action-menu--hover">
                    <button class="watchlist-kebab-btn" type="button" title="Actions" aria-label="Actions for ${escapeHtml(item.artistName)}" aria-haspopup="menu" aria-controls="${menuId}" data-artist-menu-toggle="${escapeHtml(String(item.artistId || ''))}" aria-expanded="false">
                        <i class="fa-solid fa-ellipsis-vertical"></i>
                    </button>
                    <div class="watchlist-action-dropdown watchlist-action-dropdown--hover" id="${menuId}" role="menu" data-artist-menu="${escapeHtml(String(item.artistId || ''))}" hidden>
                        <button class="dropdown-item" role="menuitem" data-artist-action="settings" data-artist-id="${escapeHtml(String(item.artistId || ''))}" data-artist-name="${escapeHtml(item.artistName)}" data-artist-folder="${escapeHtml(item.destinationFolderId == null ? '' : String(item.destinationFolderId))}" data-artist-folder-override="${escapeHtml(item.destinationFolderOverride == null ? '' : String(item.destinationFolderOverride))}" data-artist-groups="${escapeHtml(JSON.stringify(item.watchedAlbumGroups ?? null))}" data-artist-top-songs="${escapeHtml(item.topSongsEnabled == null ? '' : String(item.topSongsEnabled))}" data-artist-latest="${escapeHtml(item.latestReleasesOnly == null ? '' : String(item.latestReleasesOnly))}" data-artist-engine="${escapeHtml(item.preferredEngine || '')}" data-artist-engine-order="${escapeHtml(JSON.stringify(item.downloadEngineOrder || null))}" data-artist-routing-rules="${escapeHtml(JSON.stringify(item.routingRules || []))}" data-artist-atmos-folder="${escapeHtml(item.atmosDestinationFolderId == null ? '' : String(item.atmosDestinationFolderId))}" data-artist-atmos-folder-override="${escapeHtml(item.atmosDestinationFolderOverride == null ? '' : String(item.atmosDestinationFolderOverride))}" data-artist-download-mode="${escapeHtml(item.downloadVariantMode || '')}" data-artist-top-songs-sync="${escapeHtml(item.topSongsSyncMode || 'mirror')}" data-artist-discography="${escapeHtml(item.downloadDiscographyEnabled == null ? '' : String(item.downloadDiscographyEnabled))}" data-artist-block-rules="${escapeHtml(JSON.stringify(item.ignoreRules || []))}" type="button">
                            <i class="fa-solid fa-gear"></i>
                            <span>Settings</span>
                        </button>
                        <button class="dropdown-item danger" role="menuitem" data-watchlist-remove="${escapeHtml(String(item.artistId || ''))}" type="button">
                            <i class="fa-solid fa-trash"></i>
                            <span>Unmonitor</span>
                        </button>
                    </div>
                </div>
                <div class="watchlist-card-strip">
                    <div class="watchlist-card-name">${escapeHtml(item.artistName)}</div>
                </div>
            </div>`;
        }).join('');

        const closeArtistActionMenus = () => {
            container.querySelectorAll('[data-artist-menu]').forEach(menu => {
                menu.hidden = true;
            });
            container.querySelectorAll('[data-artist-menu-toggle]').forEach(toggle => {
                toggle.setAttribute('aria-expanded', 'false');
            });
        };

        container.querySelectorAll('[data-artist-menu-toggle]').forEach(button => {
            button.addEventListener('click', (event) => {
                event.stopPropagation();
                const artistId = button.dataset.artistMenuToggle;
                const menu = artistId
                    ? container.querySelector(`[data-artist-menu="${escapeSelectorValue(artistId)}"]`)
                    : null;
                const shouldOpen = Boolean(menu?.hidden);
                closeArtistActionMenus();
                if (menu && shouldOpen) {
                    menu.hidden = false;
                    button.setAttribute('aria-expanded', 'true');
                }
            });
        });

        container.querySelectorAll('[data-artist-menu]').forEach(menu => {
            menu.addEventListener('click', event => event.stopPropagation());
        });

        if (container.dataset.artistMenuBound !== 'true') {
            document.addEventListener('click', () => {
                closeArtistActionMenus();
            });
            container.dataset.artistMenuBound = 'true';
        }

        container.querySelectorAll('[data-artist-action="settings"]').forEach(button => {
            button.addEventListener('click', async () => {
                const artistId = button.dataset.artistId;
                if (!artistId) {
                    return;
                }

                closeArtistActionMenus();
                try {
                    const savedSettings = await openArtistSettingsPanel({
                        artistId,
                        artistName: button.dataset.artistName || 'Artist',
                        currentFolderId: button.dataset.artistFolder || '',
                        currentFolderOverride: button.dataset.artistFolderOverride || '',
                        currentGroups: parseArtistSettingsGroups(button.dataset.artistGroups),
                        currentTopSongs: button.dataset.artistTopSongs || '',
                        currentLatestOnly: button.dataset.artistLatest || '',
                        currentPreferredEngine: button.dataset.artistEngine || '',
                        currentDownloadEngineOrder: parseArtistDownloadEngineOrder(button.dataset.artistEngineOrder),
                        currentRoutingRules: parseArtistRoutingRules(button.dataset.artistRoutingRules),
                        currentAtmosFolderId: button.dataset.artistAtmosFolder || '',
                        currentAtmosFolderOverride: button.dataset.artistAtmosFolderOverride || '',
                        currentDownloadMode: button.dataset.artistDownloadMode || 'standard',
                        currentTopSongsSyncMode: button.dataset.artistTopSongsSync || 'mirror',
                        currentDiscography: button.dataset.artistDiscography || '',
                        currentBlockRules: parseArtistRoutingRules(button.dataset.artistBlockRules)
                    });
                    if (savedSettings !== null) {
                        button.dataset.artistFolder = savedSettings.folderId;
                        button.dataset.artistFolderOverride = String(savedSettings.destinationFolderOverride);
                        button.dataset.artistGroups = JSON.stringify(savedSettings.groups);
                        button.dataset.artistTopSongs = String(savedSettings.topSongs);
                        button.dataset.artistLatest = String(savedSettings.latest);
                        button.dataset.artistEngine = savedSettings.preferredEngine;
                        button.dataset.artistEngineOrder = JSON.stringify(savedSettings.downloadEngineOrder || null);
                        button.dataset.artistRoutingRules = JSON.stringify(savedSettings.routingRules);
                        button.dataset.artistAtmosFolder = savedSettings.atmosFolderId;
                        button.dataset.artistAtmosFolderOverride = String(savedSettings.atmosDestinationFolderOverride);
                        button.dataset.artistDownloadMode = savedSettings.downloadVariantMode;
                        button.dataset.artistTopSongsSync = savedSettings.topSongsSyncMode;
                        button.dataset.artistDiscography = String(savedSettings.downloadDiscography);
                        button.dataset.artistBlockRules = JSON.stringify(savedSettings.blockRules);
                    }
                } catch (error) {
                    showToast(`Artist settings failed: ${error.message}`, true);
                }
            });
        });

        container.querySelectorAll('[data-watchlist-remove]').forEach(button => {
            button.addEventListener('click', async () => {
                const artistId = button.dataset.watchlistRemove;
                if (!artistId) return;
                const confirmed = await confirmWithAppUi(
                    'Stop monitoring this artist? Existing downloads are kept.',
                    { title: 'Unmonitor Artist', okText: 'Unmonitor' });
                if (!confirmed) {
                    return;
                }
                const card = button.closest('.watchlist-artist-card');
                const strip = button.closest('.watchlist-card-strip');
                const previousOpacity = card ? card.style.opacity : '';
                button.disabled = true;
                if (card) {
                    card.style.opacity = '0.45';
                }
                try {
                    await fetchJson(`/api/library/watchlist/${artistId}`, { method: 'DELETE' });
                    emitActivitiesLiveUpdate('watchlist', { action: 'remove', artistId });
                    if (card) {
                        card.remove();
                    }
                    if (!container.querySelector('.watchlist-artist-card')) {
                        container.innerHTML = '<div class="watchlist-empty-state">No monitored artists yet.</div>';
                    }
                } catch (error) {
                    button.disabled = false;
                    if (card) {
                        card.style.opacity = previousOpacity;
                    }
                    if (strip) {
                        strip.classList.remove('is-busy');
                    }
                    showToast(`Watchlist remove failed: ${error.message}`, true);
                }
            });
        });

        container.querySelectorAll('[data-watchlist-open]').forEach(button => {
            button.addEventListener('click', () => {
                const deezerId = button.dataset.watchlistDeezer || '';
                const spotifyId = button.dataset.watchlistSpotify || '';
                const fallbackId = button.dataset.watchlistOpen || '';
                if (deezerId) { globalThis.location.href = `/Artist?id=${encodeURIComponent(deezerId)}&source=deezer`; return; }
                if (spotifyId) { globalThis.location.href = `/Artist?id=${encodeURIComponent(spotifyId)}&source=spotify`; return; }
                // The fallback is the internal library artist id, not a Deezer id.
                if (fallbackId) { globalThis.location.href = `/Library/Artist/${encodeURIComponent(fallbackId)}`; }
            });
        });
        container.dataset.loadState = 'ready';
        container.dataset.stale = 'false';
    } catch (error) {
        if (signal.aborted) {
            return;
        }
        container.dataset.loadState = 'error';
        container.innerHTML = `<div class="watchlist-empty-state">Failed to load watchlist: ${escapeHtml(error?.message || 'Unknown error')}</div>`;
    }
}

function navigateToPlaylistTracklist(source, sourceId) {
    if (!sourceId) {
        return;
    }
    const normalizedSource = String(source || '').toLowerCase();
    let type = 'playlist';
    if (normalizedSource === 'smarttracklist') {
        type = 'smarttracklist';
    } else if (normalizedSource === 'recommendations') {
        type = 'recommendation';
    }
    const query = new URLSearchParams({
        id: String(sourceId),
        type
    });
    if (normalizedSource && normalizedSource !== 'deezer') {
        query.set('source', normalizedSource);
    }
    if (normalizedSource === 'recommendations') {
        const stationMatch = /^daily-rotation:l(\d+):f\d+$/i.exec(String(sourceId));
        if (stationMatch?.[1]) {
            query.set('libraryId', stationMatch[1]);
        }
    }
    globalThis.location.href = `/Tracklist?${query.toString()}`;
}

function normalizeBlocklistField(field) {
    const normalized = String(field || '').trim().toLowerCase();
    if (normalized === 'track' || normalized === 'artist' || normalized === 'album') {
        return normalized;
    }
    return '';
}

function isPlaylistBlockedPaneActiveForRefresh() {
    const watchlistPane = document.getElementById('watchlist-content');
    const blockedPane = document.getElementById('watchlist-blocked-content');
    return Boolean(
        blockedPane
        && (blockedPane.classList.contains('active') || blockedPane.classList.contains('show'))
        && (!watchlistPane || watchlistPane.classList.contains('active') || watchlistPane.classList.contains('show')));
}

let playlistBlockedLoadPromise = null;
let playlistBlockedRefreshQueued = false;
let playlistBlockedAbortController = null;

if (typeof globalThis.addEventListener === 'function') {
    globalThis.addEventListener('pagehide', () => {
        playlistBlockedAbortController?.abort();
    });
}

function loadPlaylistBlockedRules() {
    if (playlistBlockedLoadPromise) {
        playlistBlockedRefreshQueued = true;
        return playlistBlockedLoadPromise;
    }

    playlistBlockedAbortController = new AbortController();
    const signal = playlistBlockedAbortController.signal;
    playlistBlockedLoadPromise = loadPlaylistBlockedRulesCore(signal).finally(() => {
        playlistBlockedLoadPromise = null;
        playlistBlockedAbortController = null;
        if (playlistBlockedRefreshQueued) {
            playlistBlockedRefreshQueued = false;
            const container = document.getElementById('blockedWatchlistContainer');
            if (isPlaylistBlockedPaneActiveForRefresh()) {
                void loadPlaylistBlockedRules();
            } else if (container) {
                container.dataset.stale = 'true';
            }
        }
    });
    return playlistBlockedLoadPromise;
}

// The Blocked tab is the global blocklist surface: every entry rendered here is a
// global block that applies to recommendations, watchlists, auto playlists and downloads.
// Saved per-playlist ignore records load beside it so the tab also shows what a
// monitored playlist already refuses, without converting them into global rules.
let blockedWatchlistEntries = [];
let blockedIgnoredEntries = [];
let blockedWatchlistFilter = 'all';
let blockedWatchlistQuery = '';

function normalizeBlockedTrackEntries(rows) {
    const seen = new Set();
    return (Array.isArray(rows) ? rows : [])
        .map(row => {
            const source = String(row?.source || '').trim().toLowerCase();
            const sourceId = String(row?.sourceId || '').trim();
            const trackSourceId = String(row?.trackSourceId || '').trim();
            if (!source || !sourceId || !trackSourceId) {
                return null;
            }
            const key = `${source}\u001f${sourceId.toLowerCase()}\u001f${trackSourceId.toLowerCase()}`;
            if (seen.has(key)) {
                return null;
            }
            seen.add(key);
            return {
                kind: 'ignore',
                source,
                sourceId,
                playlistName: String(row?.playlistName || '').trim(),
                trackSourceId,
                title: String(row?.title || '').trim(),
                artist: String(row?.artist || '').trim(),
                album: String(row?.album || '').trim(),
                isrc: String(row?.isrc || '').trim()
            };
        })
        .filter(Boolean);
}

function normalizeBlocklistEntries(entries) {
    const seen = new Set();
    return (Array.isArray(entries) ? entries : [])
        .map(entry => {
            const id = Number(entry?.id);
            const field = normalizeBlocklistField(entry?.field);
            const value = String(entry?.value || '').trim().replace(/\s+/g, ' ');
            if (!Number.isFinite(id) || id <= 0 || !field || !value || entry?.enabled === false) {
                return null;
            }
            const key = `${field}\u001f${value.toLowerCase()}`;
            if (seen.has(key)) {
                return null;
            }
            seen.add(key);
            return { id, field, value };
        })
        .filter(Boolean);
}

function groupBlocklistEntries(entries) {
    const groups = { track: [], artist: [], album: [] };
    (Array.isArray(entries) ? entries : []).forEach(entry => {
        const field = normalizeBlocklistField(entry?.field);
        if (groups[field]) {
            groups[field].push(entry);
        }
    });
    return groups;
}

function filterBlocklistEntries(entries, filter = 'all', query = '') {
    const normalizedQuery = String(query || '').trim().toLowerCase();
    return (Array.isArray(entries) ? entries : []).filter(entry => {
        if (filter !== 'all' && entry.field !== filter) {
            return false;
        }
        const haystack = entry.kind === 'ignore'
            ? `${entry.value} ${entry.field} ${entry.playlistName || ''}`
            : `${entry.value} ${entry.field}`;
        return !normalizedQuery || haystack.toLowerCase().includes(normalizedQuery);
    });
}

function getBlocklistEntryInitials(entry) {
    const words = String(entry?.value || '').trim().split(/\s+/).filter(Boolean);
    if (words.length >= 2) {
        return (words[0][0] + words[1][0]).toUpperCase();
    }
    return (String(entry?.value || '?').slice(0, 2) || '?').toUpperCase();
}

function getBlocklistEntryArtClass(entry) {
    const key = `${entry?.field || ''}:${entry?.value || ''}`;
    let hash = 0;
    for (let index = 0; index < key.length; index += 1) {
        hash = ((hash * 31) + key.charCodeAt(index)) >>> 0;
    }
    return `blocked-art--${(hash % 8) + 1}`;
}

function getBlocklistEntryHint(field) {
    if (field === 'artist') {
        return 'Applies to every release';
    }
    if (field === 'album') {
        return 'Applies to every track';
    }
    return 'Excluded everywhere';
}

function renderBlocklistEntryCard(entry) {
    const field = normalizeBlocklistField(entry.field);
    const value = String(entry.value || '').trim();
    if (entry.kind === 'ignore') {
        const scope = entry.playlistName ? `Ignored · ${entry.playlistName}` : 'Ignored · monitored playlist';
        return `<article class="blocked-card" data-blocked-card>
        <div class="blocked-card-art ${getBlocklistEntryArtClass(entry)}" aria-hidden="true"><span>${escapeHtml(getBlocklistEntryInitials(entry))}</span></div>
        <div class="blocked-card-main">
            <div class="blocked-card-head">
                <div class="blocked-card-title">${escapeHtml(value)}</div>
                <button class="blocked-card-unblock" type="button" data-blocked-ignore-unblock
                    data-blocked-source="${escapeHtml(entry.source)}"
                    data-blocked-source-id="${escapeHtml(entry.sourceId)}"
                    data-blocked-track-source-id="${escapeHtml(entry.trackSourceId)}">
                    <i class="fa-solid fa-rotate-left" aria-hidden="true"></i> Unblock
                </button>
            </div>
            <div class="blocked-card-sub">${escapeHtml(scope)}</div>
            <div class="blocked-card-meta">
                <span class="blocked-card-tag"><i class="fa-solid fa-eye-slash" aria-hidden="true"></i> Playlist ignore</span>
                <span class="blocked-card-id">${escapeHtml(entry.source)} · ${escapeHtml(entry.trackSourceId)}</span>
            </div>
        </div>
    </article>`;
    }
    const subtitle = field === 'artist'
        ? 'Blocked artist · every release'
        : field === 'album'
            ? 'Blocked album · every track'
            : 'Blocked track · every source';
    return `<article class="blocked-card" data-blocked-card>
        <div class="blocked-card-art ${getBlocklistEntryArtClass(entry)}" aria-hidden="true"><span>${escapeHtml(getBlocklistEntryInitials(entry))}</span></div>
        <div class="blocked-card-main">
            <div class="blocked-card-head">
                <div class="blocked-card-title">${escapeHtml(value)}</div>
                <button class="blocked-card-unblock" type="button" data-blocked-unblock="${escapeHtml(String(entry.id))}">
                    <i class="fa-solid fa-rotate-left" aria-hidden="true"></i> Unblock
                </button>
            </div>
            <div class="blocked-card-sub">${escapeHtml(subtitle)}</div>
            <div class="blocked-card-meta">
                <span class="blocked-card-tag"><i class="fa-solid fa-ban" aria-hidden="true"></i> Global block</span>
                <span class="blocked-card-id">${escapeHtml(field)} · id ${escapeHtml(String(entry.id))}</span>
            </div>
        </div>
    </article>`;
}

function renderBlockedWatchlistSection(field, title, entries, hasActiveFilter) {
    const icon = field === 'artist' ? 'fa-microphone-lines' : field === 'album' ? 'fa-compact-disc' : 'fa-music';
    const cards = entries.map(renderBlocklistEntryCard).join('');
    const emptyTitle = hasActiveFilter ? 'No matches' : `No blocked ${title.toLowerCase()}`;
    const emptySub = hasActiveFilter ? 'Try a different search or filter.' : `${title} you block will appear here.`;
    return `<section class="blocked-section" data-blocked-section="${field}" aria-labelledby="blocked-section-${field}">
        <header class="blocked-section-head">
            <div class="blocked-section-title">
                <span class="blocked-section-icon" aria-hidden="true"><i class="fa-solid ${icon}"></i></span>
                <h3 id="blocked-section-${field}">${title}</h3>
                <span class="blocked-section-count" data-blocked-section-count>${entries.length}</span>
            </div>
            <span class="blocked-section-hint">${getBlocklistEntryHint(field)}</span>
        </header>
        <div class="blocked-section-body">
            ${cards}
            <div class="blocked-empty" data-blocked-empty ${entries.length ? 'hidden' : ''}>
                <span class="blocked-empty-icon" aria-hidden="true"><i class="fa-solid fa-check"></i></span>
                <strong>${emptyTitle}</strong>
                <span>${emptySub}</span>
            </div>
        </div>
    </section>`;
}

function renderBlockedWatchlist(entries, options = {}) {
    const filter = options.filter || 'all';
    const query = options.query || '';
    const hasActiveFilter = filter !== 'all' || Boolean(String(query).trim());
    const groups = groupBlocklistEntries(filterBlocklistEntries(entries, filter, query));
    return `<div class="blocked-items-layout">
        ${renderBlockedWatchlistSection('track', 'Tracks', groups.track, hasActiveFilter)}
        <div class="blocked-items-rail">
            ${renderBlockedWatchlistSection('artist', 'Artists', groups.artist, hasActiveFilter)}
            ${renderBlockedWatchlistSection('album', 'Albums', groups.album, hasActiveFilter)}
        </div>
    </div>`;
}

function updateBlockedWatchlistBadge() {
    const badge = document.getElementById('blockedWatchlistTabCount');
    if (!badge) {
        return;
    }
    const total = blockedWatchlistEntries.length + blockedIgnoredEntries.length;
    badge.textContent = String(total);
    badge.hidden = total === 0;
}

function buildBlockedDisplayEntries() {
    const global = blockedWatchlistEntries.map(entry => ({ ...entry, kind: entry.kind || 'global' }));
    const ignored = blockedIgnoredEntries.map(entry => ({
        ...entry,
        field: 'track',
        value: entry.title || entry.trackSourceId
    }));
    return global.concat(ignored);
}

function renderBlockedWatchlistInto(container) {
    if (!container) {
        return;
    }
    const entries = buildBlockedDisplayEntries();
    container.innerHTML = entries.length
        ? renderBlockedWatchlist(entries, { filter: blockedWatchlistFilter, query: blockedWatchlistQuery })
        : '<div class="watchlist-empty-state blocked-items-empty">No blocked items configured yet.</div>';
    const count = document.getElementById('blockedWatchlistFilterCount');
    if (count) {
        const shown = filterBlocklistEntries(entries, blockedWatchlistFilter, blockedWatchlistQuery).length;
        count.textContent = shown === entries.length
            ? `${shown} blocked`
            : `${shown} of ${entries.length} shown`;
    }
    container.querySelectorAll('[data-blocked-unblock]').forEach(button => {
        button.addEventListener('click', () => {
            void unblockBlockedWatchlistEntry(button);
        });
    });
    container.querySelectorAll('[data-blocked-ignore-unblock]').forEach(button => {
        button.addEventListener('click', () => {
            void unblockIgnoredWatchlistEntry(button);
        });
    });
}

function applyBlockedWatchlistFilters() {
    renderBlockedWatchlistInto(document.getElementById('blockedWatchlistContainer'));
}

async function unblockBlockedWatchlistEntry(button) {
    const id = Number(button?.dataset?.blockedUnblock);
    if (!Number.isFinite(id) || id <= 0) {
        return;
    }
    const entry = blockedWatchlistEntries.find(item => item.id === id);
    if (!entry) {
        return;
    }
    button.disabled = true;
    try {
        const result = await fetchJson(`/api/library/blocklist/${encodeURIComponent(String(id))}`, { method: 'DELETE' });
        if (!result || result.removed !== true) {
            throw new Error('The blocklist entry was not removed.');
        }
        blockedWatchlistEntries = blockedWatchlistEntries.filter(item => item.id !== id);
        renderBlockedWatchlistInto(document.getElementById('blockedWatchlistContainer'));
        updateBlockedWatchlistBadge();
        showToast(`Unblocked ${entry.value}.`);
    } catch (error) {
        button.disabled = false;
        showToast(`Failed to unblock ${entry.value}: ${error?.message || 'Unknown error'}`, true);
    }
}

async function unblockIgnoredWatchlistEntry(button) {
    const source = String(button?.dataset?.blockedSource || '').trim();
    const sourceId = String(button?.dataset?.blockedSourceId || '').trim();
    const trackSourceId = String(button?.dataset?.blockedTrackSourceId || '').trim();
    if (!source || !sourceId || !trackSourceId) {
        return;
    }
    const entry = blockedIgnoredEntries.find(item =>
        item.source === source
        && item.sourceId === sourceId
        && item.trackSourceId === trackSourceId);
    if (!entry) {
        return;
    }
    button.disabled = true;
    try {
        const result = await fetchJson(
            `/api/library/playlists/${encodeURIComponent(source)}/${encodeURIComponent(sourceId)}/ignore/${encodeURIComponent(trackSourceId)}`,
            { method: 'DELETE' });
        if (!result || result.removed !== true) {
            throw new Error('The ignore record was not removed.');
        }
        blockedIgnoredEntries = blockedIgnoredEntries.filter(item =>
            !(item.source === source && item.sourceId === sourceId && item.trackSourceId === trackSourceId));
        renderBlockedWatchlistInto(document.getElementById('blockedWatchlistContainer'));
        updateBlockedWatchlistBadge();
        showToast(`Ignored ${entry.value || entry.trackSourceId} removed from ${entry.playlistName || source}.`);
    } catch (error) {
        button.disabled = false;
        showToast(`Failed to unblock ${entry.value || entry.trackSourceId}: ${error?.message || 'Unknown error'}`, true);
    }
}

function bindBlockedWatchlistFilters() {
    if (typeof document.querySelectorAll !== 'function') {
        return;
    }
    const searchInput = document.getElementById('blockedWatchlistSearchInput');
    if (searchInput && searchInput.dataset.blockedFilterBound !== 'true') {
        searchInput.dataset.blockedFilterBound = 'true';
        searchInput.addEventListener('input', () => {
            blockedWatchlistQuery = String(searchInput.value || '');
            applyBlockedWatchlistFilters();
        });
    }
    document.querySelectorAll('[data-blocked-filter]').forEach(button => {
        if (button.dataset.blockedFilterBound === 'true') {
            return;
        }
        button.dataset.blockedFilterBound = 'true';
        button.addEventListener('click', () => {
            blockedWatchlistFilter = button.dataset.blockedFilter || 'all';
            document.querySelectorAll('[data-blocked-filter]').forEach(other => {
                const active = other === button;
                other.classList.toggle('is-active', active);
                other.setAttribute('aria-pressed', String(active));
            });
            applyBlockedWatchlistFilters();
        });
    });
}

async function loadPlaylistBlockedRulesCore(signal) {
    const container = document.getElementById('blockedWatchlistContainer');
    if (!container) {
        return;
    }
    container.dataset.loadState = 'loading';
    try {
        const [blocklistRaw, ignoredRaw] = await Promise.all([
            fetchJson('/api/library/blocklist', { signal }),
            fetchJson('/api/library/playlists/blocked-track-details', { signal })
        ]);
        if (signal.aborted) return;

        blockedWatchlistEntries = normalizeBlocklistEntries(blocklistRaw);
        blockedIgnoredEntries = normalizeBlockedTrackEntries(ignoredRaw);
        renderBlockedWatchlistInto(container);
        updateBlockedWatchlistBadge();
        container.dataset.stale = 'false';
        container.dataset.loadState = 'ready';
    } catch (error) {
        if (signal.aborted) return;
        container.dataset.loadState = 'error';
        container.innerHTML = `<div class="watchlist-empty-state">Failed to load blocked items: ${escapeHtml(error?.message || 'Unknown error')}</div>`;
    }
}

function renderSharedPlaylistActions(options = {}) {
    const renderer = globalThis.renderSharedPlaylistActionButtons;
    if (typeof renderer !== 'function') {
        return '';
    }
    return renderer(options);
}

function renderPlaylistReorderActions(item) {
    const source = escapeHtml(String(item?.source || ''));
    const sourceId = escapeHtml(String(item?.sourceId || ''));
    return `
        <button class="dropdown-item" role="menuitem" type="button" data-playlist-move="up" data-playlist-source="${source}" data-playlist-id="${sourceId}">
            <i class="fa-solid fa-arrow-up"></i><span>Move up</span>
        </button>
        <button class="dropdown-item" role="menuitem" type="button" data-playlist-move="down" data-playlist-source="${source}" data-playlist-id="${sourceId}">
            <i class="fa-solid fa-arrow-down"></i><span>Move down</span>
        </button>`;
}

function parseArtistSettingsGroups(rawValue) {
    const raw = String(rawValue ?? '').trim();
    if (raw === '' || raw === 'null') {
        // Never configured - distinct from an explicitly empty selection.
        return null;
    }
    try {
        const parsed = JSON.parse(raw);
        return Array.isArray(parsed) ? parsed.map(value => String(value || '').toLowerCase()) : null;
    } catch {
        return null;
    }
}

function parseArtistRoutingRules(rawValue) {
    try {
        const parsed = JSON.parse(String(rawValue || '[]'));
        return Array.isArray(parsed) ? parsed : [];
    } catch {
        return [];
    }
}

function parseArtistDownloadEngineOrder(rawValue) {
    try {
        const parsed = JSON.parse(String(rawValue || 'null'));
        return parsed && typeof parsed === 'object' ? parsed : null;
    } catch {
        return null;
    }
}

function createArtistWatchOption(id, label, checked) {
    const row = document.createElement('label');
    row.className = 'checkbox-group';
    const input = document.createElement('input');
    input.type = 'checkbox';
    input.id = id;
    input.checked = checked;
    const text = document.createElement('span');
    text.textContent = label;
    row.appendChild(input);
    row.appendChild(text);
    return row;
}

function resolveArtistWatchOptionChecked(id, value, selectedGroups, topSongsEnabled, latestOnly) {
    if (value) {
        return selectedGroups.includes(value);
    }

    if (id === 'artist-watch-top-songs') {
        return topSongsEnabled;
    }

    return latestOnly;
}

function resolveRoutingOperatorOptions(field) {
    if (field === 'explicit') {
        return [['is_true', 'explicit only'], ['is_false', 'clean only']];
    }

    if (field === 'year') {
        return [['equals', 'equals'], ['gte', 'at least'], ['lte', 'at most']];
    }

    return [['contains', 'contains'], ['equals', 'equals'], ['starts_with', 'starts with']];
}

function resolveArtistSettingsDefaults(currentGroups, currentTopSongs, currentLatestOnly, globalSettings) {
    // A non-empty list is the saved selection; an empty list is a deliberate "none"
    // (for example top songs only); null means the artist was never configured.
    const isExplicitNone = Array.isArray(currentGroups) && currentGroups.length === 0;
    const selectedGroups = Array.isArray(currentGroups) && currentGroups.length > 0
        ? currentGroups
        : isExplicitNone
            ? []
            : ['album', 'single'];
    const topSongsEnabled = currentTopSongs === ''
        ? false
        : currentTopSongs === 'true';
    const latestOnly = currentLatestOnly === ''
        ? false
        : currentLatestOnly === 'true';

    return { selectedGroups, topSongsEnabled, latestOnly };
}

function appendArtistSettingsFolderOptions(select, folders) {
    folders.forEach((folder) => {
        const option = document.createElement('option');
        option.value = String(folder.id ?? '');
        option.textContent = String(folder.displayName || 'Folder');
        select.appendChild(option);
    });
}

// A stored value whose option disappeared (folder unshared, engine retired) used to make
// select.value silently fall back to '', so the next Save cleared the configured value.
// Represent the stored value explicitly and mark it as unavailable instead.
function ensureSelectValueRepresented(select, value, unavailableLabel = 'Saved value') {
    const normalized = String(value ?? '').trim();
    if (!select || !normalized) {
        return false;
    }

    const options = Array.from(select.options || []);
    const exact = options.find(option => String(option.value) === normalized);
    if (exact) {
        select.value = exact.value;
        return false;
    }

    const caseInsensitive = options.find(option =>
        String(option.value).trim().toLowerCase() === normalized.toLowerCase());
    if (caseInsensitive) {
        select.value = caseInsensitive.value;
        return false;
    }

    const option = document.createElement('option');
    option.value = normalized;
    option.textContent = `${unavailableLabel} ${normalized} (not in the current list)`;
    option.dataset.unavailableStoredValue = 'true';
    select.appendChild(option);
    select.value = normalized;
    return true;
}

function collectArtistWatchSelection(panel) {
    const collectGroup = (id, value) => panel.querySelector(`#${id}`)?.checked ? value : null;
    const downloadDiscographyEnabled = panel.querySelector('#artist-watch-discography')?.checked === true;
    const watchedArtistAlbumGroup = downloadDiscographyEnabled
        ? ['album', 'single', 'compilation', 'appears_on']
        : [
            collectGroup('artist-watch-album', 'album'),
            collectGroup('artist-watch-single', 'single'),
            collectGroup('artist-watch-compilation', 'compilation'),
            collectGroup('artist-watch-appears-on', 'appears_on')
        ].filter(Boolean);
    return {
        downloadDiscographyEnabled,
        watchedArtistAlbumGroup,
        watchArtistTopSongsEnabled: !downloadDiscographyEnabled
            && panel.querySelector('#artist-watch-top-songs')?.checked === true,
        watchArtistLatestReleasesOnly: !downloadDiscographyEnabled
            && panel.querySelector('#artist-watch-latest-releases')?.checked === true
    };
}

function validateArtistWatchSelection(selection) {
    if (selection.watchedArtistAlbumGroup.length === 0 && !selection.watchArtistTopSongsEnabled) {
        return 'Select at least one artist watch option.';
    }

    return null;
}

function createArtistWatchOptionsSection(currentDiscography, latestOnly, selectedGroups, topSongsEnabled) {
    const artistOptionsSection = document.createElement('div');
    artistOptionsSection.className = 'playlist-settings-section';
    const artistOptionsTitle = document.createElement('div');
    artistOptionsTitle.className = 'playlist-settings-section-title';
    artistOptionsTitle.textContent = 'Artist watch options';
    const artistOptionsGrid = document.createElement('div');
    artistOptionsGrid.className = 'artist-watch-options-grid';
    const downloadDiscography = currentDiscography === ''
        ? latestOnly !== true
        : currentDiscography === 'true';
    const latestOnlyChecked = downloadDiscography ? false : latestOnly;
    const discographyOption = createArtistWatchOption('artist-watch-discography', 'Discography', downloadDiscography);
    discographyOption.classList.add('artist-watch-option-discography');
    artistOptionsGrid.appendChild(discographyOption);
    const coveredOptions = [
        ['artist-watch-album', 'Album', 'album'],
        ['artist-watch-single', 'Single', 'single'],
        ['artist-watch-compilation', 'Compilation', 'compilation'],
        ['artist-watch-appears-on', 'Appears On', 'appears_on'],
        ['artist-watch-top-songs', "Spotify's Top Songs", null],
        ['artist-watch-latest-releases', 'Latest Releases', null]
    ];
    coveredOptions.forEach(([id, label, value]) => {
        const checked = resolveArtistWatchOptionChecked(id, value, selectedGroups, topSongsEnabled, latestOnlyChecked);
        artistOptionsGrid.appendChild(createArtistWatchOption(id, label, checked));
    });
    const latestOnlyInput = artistOptionsGrid.querySelector('#artist-watch-latest-releases');
    const discographyInput = artistOptionsGrid.querySelector('#artist-watch-discography');
    const coveredInputs = [
        'artist-watch-album',
        'artist-watch-single',
        'artist-watch-compilation',
        'artist-watch-appears-on',
        'artist-watch-top-songs',
        'artist-watch-latest-releases'
    ]
        .map(id => artistOptionsGrid.querySelector(`#${id}`))
        .filter(Boolean);
    const syncDiscographyCoveredOptions = () => {
        const discographySelected = discographyInput?.checked === true;
        coveredInputs.forEach(input => {
            input.disabled = discographySelected;
            input.closest('.checkbox-group')?.classList.toggle('is-disabled', discographySelected);
        });
    };
    latestOnlyInput?.addEventListener('change', () => {
        if (latestOnlyInput.checked && discographyInput) {
            discographyInput.checked = false;
            syncDiscographyCoveredOptions();
        }
    });
    discographyInput?.addEventListener('change', () => {
        if (discographyInput.checked && latestOnlyInput) {
            latestOnlyInput.checked = false;
        }
        syncDiscographyCoveredOptions();
    });
    syncDiscographyCoveredOptions();
    artistOptionsSection.appendChild(artistOptionsTitle);
    artistOptionsSection.appendChild(artistOptionsGrid);

    return artistOptionsSection;
}

const playlistSyncTargetOptions = [
    { value: 'plex', label: 'Plex' },
    { value: 'jellyfin', label: 'Jellyfin' },
    { value: 'navidrome', label: 'Navidrome' }
];

let watchlistDownloadSourceCatalogPromise = null;

async function getWatchlistDownloadSourceCatalog() {
    if (!watchlistDownloadSourceCatalogPromise) {
        watchlistDownloadSourceCatalogPromise = fetchJson('/api/download-sources')
            .then(payload => {
                const options = Array.isArray(payload?.watchlist) ? payload.watchlist : [];
                const defaultDownloadEngineOrder = Array.isArray(payload?.defaultDownloadEngineOrder)
                    ? payload.defaultDownloadEngineOrder
                    : [];
                if (options.length === 0) {
                    throw new Error('Download source options unavailable.');
                }

                return {
                    options: [
                        ...options.map(option => ({
                            value: String(option.value || '').trim(),
                            label: String(option.label || option.value || '').trim()
                        })).filter(option => option.value && option.label)
                    ],
                    defaultDownloadEngineOrder
                };
            })
            .catch(error => {
                // A rejected catalog must not stay cached: the next panel would fail forever
                // even after the endpoint recovered.
                watchlistDownloadSourceCatalogPromise = null;
                throw error;
            });
    }

    return watchlistDownloadSourceCatalogPromise;
}

function normalizeWatchlistDownloadEngineOrderConfig(config, defaults) {
    const defaultEngines = Array.isArray(defaults) ? defaults : [];
    const incoming = config && typeof config === 'object' ? config : {};
    const incomingEngines = Array.isArray(incoming.engines) ? incoming.engines : [];
    const byEngine = new Map(defaultEngines.map(engine => [String(engine.engine || '').toLowerCase(), engine]));
    const normalized = { enabled: true, engines: [] };
    const seenEngines = new Set();

    incomingEngines.forEach(engineConfig => {
        const engineKey = String(engineConfig?.engine || '').trim().toLowerCase();
        const defaultEngine = byEngine.get(engineKey);
        if (!defaultEngine || seenEngines.has(engineKey)) {
            return;
        }

        seenEngines.add(engineKey);
        normalized.engines.push(normalizeWatchlistDownloadEngineOrderItem(engineConfig, defaultEngine));
    });

    defaultEngines.forEach(defaultEngine => {
        const engineKey = String(defaultEngine.engine || '').trim().toLowerCase();
        if (!engineKey || seenEngines.has(engineKey)) {
            return;
        }

        normalized.engines.push(normalizeWatchlistDownloadEngineOrderItem(defaultEngine, defaultEngine));
    });

    return normalized;
}

function normalizeWatchlistDownloadEngineOrderItem(engineConfig, defaultEngine) {
    const defaultQualities = Array.isArray(defaultEngine.qualities) ? defaultEngine.qualities : [];
    const incomingQualities = Array.isArray(engineConfig?.qualities) ? engineConfig.qualities : [];
    const incomingByQuality = new Map();

    incomingQualities.forEach(qualityConfig => {
        const qualityKey = String(qualityConfig?.quality || '').trim().toLowerCase();
        if (!qualityKey || incomingByQuality.has(qualityKey)) {
            return;
        }

        incomingByQuality.set(qualityKey, qualityConfig);
    });

    const qualities = defaultQualities.map(defaultQuality => {
        const qualityKey = String(defaultQuality.quality || '').trim().toLowerCase();
        const incomingQuality = incomingByQuality.get(qualityKey);
        return {
            quality: defaultQuality.quality,
            label: defaultQuality.label,
            enabled: incomingQuality ? incomingQuality.enabled !== false : defaultQuality.enabled !== false
        };
    });

    return {
        engine: defaultEngine.engine,
        label: defaultEngine.label,
        enabled: engineConfig?.enabled !== false,
        qualities
    };
}

function createWatchlistDownloadEngineOrderSection(config, defaults) {
    const section = document.createElement('div');
    section.className = 'playlist-settings-section watchlist-engine-order-section';
    const toggle = document.createElement('div');
    toggle.className = 'watchlist-engine-order-toggle';
    const title = document.createElement('div');
    title.className = 'playlist-settings-section-title';
    title.textContent = 'Custom download sources';
    const editButton = document.createElement('button');
    editButton.type = 'button';
    editButton.className = 'btn btn-secondary action-btn btn-sm watchlist-engine-order-edit';
    editButton.textContent = 'Edit selection';
    editButton.setAttribute('aria-expanded', 'false');
    toggle.appendChild(title);
    toggle.appendChild(editButton);
    const summary = document.createElement('div');
    summary.className = 'watchlist-engine-order-summary';
    const panel = document.createElement('div');
    panel.className = 'watchlist-engine-order-panel';
    panel.hidden = true;
    const list = document.createElement('div');
    list.className = 'watchlist-engine-order-list';
    const footer = document.createElement('div');
    footer.className = 'watchlist-engine-order-footer';
    footer.textContent = 'Choose which sources and qualities Custom mode may use. Highest available quality remains the fixed priority.';
    panel.appendChild(list);
    panel.appendChild(footer);
    section.appendChild(toggle);
    section.appendChild(summary);
    section.appendChild(panel);
    renderWatchlistDownloadEngineOrder(list, config, defaults, () => {
        updateWatchlistDownloadEngineOrderSummary(list, summary);
    });
    updateWatchlistDownloadEngineOrderSummary(list, summary);
    editButton.addEventListener('click', () => {
        panel.hidden = !panel.hidden;
        const expanded = !panel.hidden;
        editButton.textContent = expanded ? 'Done' : 'Edit selection';
        editButton.setAttribute('aria-expanded', expanded ? 'true' : 'false');
    });
    return { section, list, panel, summary, editButton };
}

function renderWatchlistDownloadEngineOrder(list, config, defaults, onChange) {
    const normalized = normalizeWatchlistDownloadEngineOrderConfig(config, defaults);
    list.innerHTML = '';
    normalized.engines.forEach(engine => {
        const row = document.createElement('div');
        row.className = `watchlist-engine-order-item${engine.enabled ? '' : ' is-disabled'}`;
        row.dataset.engine = engine.engine;
        row.innerHTML = `
            <div class="watchlist-engine-order-header">
                <input type="checkbox" class="watchlist-engine-order-enabled" ${engine.enabled ? 'checked' : ''} aria-label="Enable ${escapeHtml(engine.label)}">
                <span class="watchlist-engine-order-title">${escapeHtml(engine.label)}</span>
                <span class="watchlist-engine-order-status">${engine.enabled ? 'enabled' : 'disabled'}</span>
            </div>
            <div class="watchlist-engine-quality-list">
                ${engine.qualities.map(quality => `
                    <label class="checkbox-group" data-quality="${escapeHtml(quality.quality)}">
                        <input type="checkbox" class="watchlist-engine-quality-enabled" ${quality.enabled ? 'checked' : ''} aria-label="Enable ${escapeHtml(engine.label)} ${escapeHtml(quality.label)}">
                        <span>${escapeHtml(quality.label)}</span>
                    </label>
                `).join('')}
            </div>
        `;
        list.appendChild(row);
    });
    bindWatchlistDownloadEngineOrderControls(list, onChange);
}

function bindWatchlistDownloadEngineOrderControls(list, onChange) {
    list.querySelectorAll('.watchlist-engine-order-item').forEach(item => {
        item.querySelector('.watchlist-engine-order-enabled')?.addEventListener('change', event => {
            const checked = event.target?.checked === true;
            item.classList.toggle('is-disabled', !checked);
            const status = item.querySelector('.watchlist-engine-order-status');
            if (status) {
                status.textContent = checked ? 'enabled' : 'disabled';
            }
            onChange?.();
        });
    });

    list.querySelectorAll('.watchlist-engine-quality-enabled').forEach(input => {
        input.addEventListener('change', () => {
            onChange?.();
        });
    });
}

function updateWatchlistDownloadEngineOrderSummary(list, summary) {
    const engineRows = Array.from(list.querySelectorAll('.watchlist-engine-order-item'));
    const enabledEngines = engineRows.filter(row => row.querySelector('.watchlist-engine-order-enabled')?.checked === true);
    const enabledQualityCount = enabledEngines.reduce((total, row) => (
        total + Array.from(row.querySelectorAll('.watchlist-engine-quality-enabled')).filter(input => input.checked === true).length
    ), 0);
    const engineLabels = enabledEngines
        .map(row => row.querySelector('.watchlist-engine-order-title')?.textContent?.trim())
        .filter(Boolean);
    const engineSummary = engineLabels.length > 0
        ? engineLabels.join(', ')
        : 'No enabled sources';
    summary.textContent = `${enabledEngines.length} enabled source${enabledEngines.length === 1 ? '' : 's'}, ${enabledQualityCount} enabled qualit${enabledQualityCount === 1 ? 'y' : 'ies'}: ${engineSummary}.`;
}

function collectWatchlistDownloadEngineOrder(panel) {
    const engines = Array.from(panel.querySelectorAll('.watchlist-engine-order-list .watchlist-engine-order-item'))
        .map(item => ({
            engine: item.dataset.engine || '',
            enabled: item.querySelector('.watchlist-engine-order-enabled')?.checked === true,
            qualities: Array.from(item.querySelectorAll('.watchlist-engine-quality-list .checkbox-group'))
                .map(qualityRow => ({
                    quality: qualityRow.dataset.quality || '',
                    enabled: qualityRow.querySelector('.watchlist-engine-quality-enabled')?.checked === true
                }))
        }))
        .filter(engine => engine.engine);

    return { enabled: true, engines };
}

const playlistDownloadModeOptions = [
    { value: 'standard', label: 'Standard only' },
    { value: 'dual_quality', label: 'Dual quality (standard + Atmos)' },
    { value: 'atmos_only', label: 'Atmos only' }
];

function createPlaylistSettingsSelectSection({
    title,
    selectClass,
    selectId,
    options,
    value,
    helpText
}) {
    const section = document.createElement('div');
    section.className = 'playlist-settings-section';
    const titleElement = document.createElement('div');
    titleElement.className = 'playlist-settings-section-title';
    titleElement.textContent = title;
    const select = document.createElement('select');
    select.className = `form-select ${selectClass}`;
    if (selectId) {
        select.id = selectId;
    }

    options.forEach(optionConfig => {
        const valueText = Array.isArray(optionConfig) ? optionConfig[0] : optionConfig.value;
        const labelText = Array.isArray(optionConfig) ? optionConfig[1] : optionConfig.label;
        select.appendChild(new Option(labelText, valueText));
    });
    select.value = value;
    section.appendChild(titleElement);
    section.appendChild(select);
    if (helpText) {
        const hint = document.createElement('div');
        hint.className = 'playlist-settings-help';
        hint.textContent = helpText;
        section.appendChild(hint);
    }

    return { section, select };
}

function normalizePlaylistSyncTargets(targets, fallbackService = null) {
    const values = Array.isArray(targets)
        ? targets
        : (fallbackService ? [fallbackService] : ['plex']);
    const normalized = [];
    values.forEach(value => {
        const target = String(value || '').trim().toLowerCase();
        if (!target || target === 'none' || normalized.includes(target)) {
            return;
        }

        if (playlistSyncTargetOptions.some(option => option.value === target)) {
            normalized.push(target);
        }
    });
    return normalized;
}

function getPrimaryPlaylistSyncTarget(syncTargets) {
    const targets = normalizePlaylistSyncTargets(syncTargets);
    return targets.length ? targets[0] : 'none';
}

async function createPlaylistSyncTargetsSection(source, sourceId, selectedTargets) {
    const section = document.createElement('div');
    section.className = 'playlist-settings-section playlist-sync-targets-section';
    const title = document.createElement('div');
    title.className = 'playlist-settings-section-title';
    title.textContent = 'Server';
    const grid = document.createElement('div');
    grid.className = 'playlist-sync-target-grid';
    const selected = new Set(normalizePlaylistSyncTargets(selectedTargets));

    const connectedTargets = await loadMergeTargetServers();
    connectedTargets.filter(option => playlistSyncTargetOptions.some(server => server.value === option.value)).forEach(option => {
        const row = document.createElement('label');
        row.className = 'checkbox-group playlist-sync-target-option';
        const input = document.createElement('input');
        input.type = 'checkbox';
        input.className = 'ps-sync-target-checkbox';
        input.value = option.value;
        input.checked = selected.has(option.value);
        input.dataset.playlistSyncTarget = source;
        input.dataset.playlistId = sourceId;
        const label = document.createElement('span');
        label.textContent = option.label;
        row.appendChild(input);
        row.appendChild(label);
        grid.appendChild(row);
    });

    const hint = document.createElement('div');
    hint.className = 'playlist-settings-help';
    hint.textContent = 'Leave all unchecked to keep downloads without recreating server playlists.';
    section.appendChild(title);
    section.appendChild(grid);
    section.appendChild(hint);
    return section;
}

function collectPlaylistSyncTargets(container, source, sourceId) {
    return Array.from(container.querySelectorAll(`[data-playlist-sync-target="${escapeSelectorValue(source)}"][data-playlist-id="${escapeSelectorValue(sourceId)}"]`))
        .filter(input => input.checked)
        .map(input => String(input.value || '').trim().toLowerCase())
        .filter(Boolean);
}

function collectPlaylistSyncTargetsFromPanel(panel) {
    return Array.from(panel.querySelectorAll('.ps-sync-target-checkbox'))
        .filter(input => input.checked)
        .map(input => String(input.value || '').trim().toLowerCase())
        .filter(Boolean);
}

async function openArtistSettingsPanel({
    artistId,
    artistName,
    currentFolderId,
    currentFolderOverride,
    currentGroups,
    currentTopSongs,
    currentLatestOnly,
    currentPreferredEngine,
    currentDownloadEngineOrder,
    currentRoutingRules,
    currentAtmosFolderId,
    currentAtmosFolderOverride,
    currentDownloadMode,
    currentTopSongsSyncMode,
    currentDiscography,
    currentBlockRules
}) {
    if (!globalThis.DeezSpoTag?.ui?.showModal) {
        throw new Error('Settings panel unavailable.');
    }

    await ensurePlaylistSettingsFoldersLoaded();
    const globalSettingsResponse = await fetchJson('/api/getSettings').catch(() => null);
    const downloadSourceCatalog = await getWatchlistDownloadSourceCatalog();
    const downloadSourceOptions = [
        { value: '', label: 'Use global settings' },
        ...downloadSourceCatalog.options
    ];
    const globalSettings = globalSettingsResponse?.settings || {};
    const { selectedGroups, topSongsEnabled, latestOnly } = resolveArtistSettingsDefaults(
        currentGroups,
        currentTopSongs,
        currentLatestOnly,
        globalSettings);
    const enabledFolders = (libraryState.folders || []).filter(isMusicRecommendationEligibleFolder);
    const panel = document.createElement('div');
    panel.className = 'playlist-settings-panel watchlist-playlist-settings';

    const intro = document.createElement('div');
    intro.className = 'playlist-settings-intro';
    intro.textContent = 'Configure where monitored artist releases and Spotify top songs are downloaded.';
    panel.appendChild(intro);

    const folderSection = document.createElement('div');
    folderSection.className = 'playlist-settings-section';
    const folderTitle = document.createElement('div');
    folderTitle.className = 'playlist-settings-section-title';
    folderTitle.textContent = 'Destination folder';
    const folderSelect = document.createElement('select');
    folderSelect.className = 'form-select ps-folder-select';
    const noFolderOption = document.createElement('option');
    noFolderOption.value = '';
    noFolderOption.textContent = 'Use global destination folder';
    folderSelect.appendChild(noFolderOption);
    folderSelect.appendChild(new Option('No folder', '__none'));
    appendArtistSettingsFolderOptions(folderSelect, enabledFolders);
    const desiredFolderValue = currentFolderOverride === 'true'
        ? (currentFolderId ? String(currentFolderId) : '__none')
        : '';
    folderSelect.value = desiredFolderValue;
    ensureSelectValueRepresented(folderSelect, desiredFolderValue, 'Folder');
    const folderHint = document.createElement('div');
    folderHint.className = 'playlist-settings-help';
    folderHint.textContent = 'Used by artist watchlist downloads, including latest releases and Spotify top songs.';
    folderSection.appendChild(folderTitle);
    folderSection.appendChild(folderSelect);
    folderSection.appendChild(folderHint);
    panel.appendChild(folderSection);

    const atmosFolderSection = document.createElement('div');
    atmosFolderSection.className = 'playlist-settings-section';
    const atmosFolderTitle = document.createElement('div');
    atmosFolderTitle.className = 'playlist-settings-section-title';
    atmosFolderTitle.textContent = 'Atmos destination folder';
    const atmosFolderSelect = document.createElement('select');
    atmosFolderSelect.className = 'form-select ps-atmos-folder-select';
    atmosFolderSelect.appendChild(new Option('Use global Atmos folder', ''));
    atmosFolderSelect.appendChild(new Option('No Atmos folder', '__none'));
    appendArtistSettingsFolderOptions(atmosFolderSelect, enabledFolders);
    const desiredAtmosFolderValue = currentAtmosFolderOverride === 'true'
        ? (currentAtmosFolderId ? String(currentAtmosFolderId) : '__none')
        : '';
    atmosFolderSelect.value = desiredAtmosFolderValue;
    ensureSelectValueRepresented(atmosFolderSelect, desiredAtmosFolderValue, 'Atmos folder');
    const atmosFolderHint = document.createElement('div');
    atmosFolderHint.className = 'playlist-settings-help';
    atmosFolderHint.textContent = 'Used when artist watchlist download mode includes Atmos.';
    atmosFolderSection.appendChild(atmosFolderTitle);
    atmosFolderSection.appendChild(atmosFolderSelect);
    atmosFolderSection.appendChild(atmosFolderHint);
    panel.appendChild(atmosFolderSection);

    const desiredEngineValue = String(currentPreferredEngine || '').toLowerCase();
    const artistEngine = createPlaylistSettingsSelectSection({
        title: 'Download engine',
        selectClass: 'ps-engine-select',
        options: downloadSourceOptions,
        value: desiredEngineValue,
        helpText: 'Selects the download source for this watched artist.'
    });
    const engineSelect = artistEngine.select;
    ensureSelectValueRepresented(engineSelect, desiredEngineValue, 'Download engine');
    panel.appendChild(artistEngine.section);
    const customEngineOrder = createWatchlistDownloadEngineOrderSection(
        currentDownloadEngineOrder,
        downloadSourceCatalog.defaultDownloadEngineOrder);
    panel.appendChild(customEngineOrder.section);
    const syncCustomEngineOrderVisibility = () => {
        customEngineOrder.section.hidden = String(engineSelect.value || '').toLowerCase() !== 'custom';
    };
    engineSelect.addEventListener('change', syncCustomEngineOrderVisibility);
    syncCustomEngineOrderVisibility();

    const artistDownloadMode = createPlaylistSettingsSelectSection({
        title: 'Download mode',
        selectClass: 'ps-download-mode-select',
        options: [{ value: '', label: 'Use global settings' }, ...playlistDownloadModeOptions],
        value: String(currentDownloadMode || '').toLowerCase()
    });
    const downloadModeSection = artistDownloadMode.section;
    const downloadModeSelect = artistDownloadMode.select;
    const syncAtmosFolderVisibility = () => {
        const inheritedDualMode = globalSettings?.multiQuality?.enabled === true
            && globalSettings?.multiQuality?.secondaryEnabled === true;
        const selectedMode = String(downloadModeSelect.value || (inheritedDualMode ? 'dual_quality' : 'standard')).toLowerCase();
        const shouldShowAtmosFolder = selectedMode === 'dual_quality' || selectedMode === 'atmos_only';
        atmosFolderSection.hidden = !shouldShowAtmosFolder;
        atmosFolderSelect.disabled = !shouldShowAtmosFolder;
    };
    downloadModeSelect.addEventListener('change', syncAtmosFolderVisibility);
    panel.appendChild(downloadModeSection);
    syncAtmosFolderVisibility();

    panel.appendChild(createArtistWatchOptionsSection(currentDiscography, latestOnly, selectedGroups, topSongsEnabled));

    const syncModeSection = document.createElement('div');
    syncModeSection.className = 'playlist-settings-section';
    const syncModeTitle = document.createElement('div');
    syncModeTitle.className = 'playlist-settings-section-title';
    syncModeTitle.textContent = 'Spotify top songs sync behavior';
    const topSongsSyncSelect = document.createElement('select');
    topSongsSyncSelect.className = 'form-select ps-sync-mode-select';
    [
        ['mirror', 'Mirror Spotify top songs'],
        ['append', 'Append new top songs only']
    ].forEach(([value, label]) => {
        topSongsSyncSelect.appendChild(new Option(label, value));
    });
    topSongsSyncSelect.value = String(currentTopSongsSyncMode || 'mirror').toLowerCase() === 'append'
        ? 'append'
        : 'mirror';
    const syncModeHint = document.createElement('div');
    syncModeHint.className = 'playlist-settings-help';
    syncModeHint.textContent = 'Applies only to Spotify top songs for this artist.';
    syncModeSection.appendChild(syncModeTitle);
    syncModeSection.appendChild(topSongsSyncSelect);
    syncModeSection.appendChild(syncModeHint);
    panel.appendChild(syncModeSection);

    const routingSection = document.createElement('div');
    routingSection.className = 'playlist-settings-section';
    const routingTitle = document.createElement('div');
    routingTitle.className = 'playlist-settings-section-title';
    routingTitle.textContent = 'Routing rules';
    const routingHelp = document.createElement('div');
    routingHelp.className = 'playlist-settings-help';
    routingHelp.textContent = 'Send matching artist watchlist downloads to a specific destination folder.';
    const rulesList = document.createElement('div');
    rulesList.className = 'playlist-routing-rules';
    const addRuleButton = document.createElement('button');
    addRuleButton.type = 'button';
    addRuleButton.className = 'btn btn-secondary action-btn btn-sm';
    addRuleButton.textContent = 'Add routing rule';

    const createRuleRow = (rule = {}) => {
        const row = document.createElement('div');
        row.className = 'routing-rule-row';
        row.innerHTML = `
            <select class="rr-field" aria-label="Rule field">
                <option value="artist">Artist</option>
                <option value="title">Title</option>
                <option value="album">Album</option>
                <option value="genre">Genre</option>
                <option value="year">Year</option>
                <option value="explicit">Explicit</option>
            </select>
            <select class="rr-operator" aria-label="Rule operator"></select>
            <div class="rr-value-wrap">
                <input class="rr-value rr-value-choice" type="text" aria-label="Rule value" />
                <select class="rr-value rr-value-explicit" aria-label="Explicit value">
                    <option value="is_true">Explicit tracks only</option>
                    <option value="is_false">Clean/non-explicit tracks only</option>
                </select>
            </div>
            <select class="rr-folder" aria-label="Destination folder">
                <option value="">No folder</option>
            </select>
            <button class="routing-rule-remove" type="button" title="Remove rule"><i class="fa-solid fa-xmark"></i></button>`;

        const supportedFields = ['artist', 'title', 'album', 'genre', 'year', 'explicit'];
        const fieldSelect = row.querySelector('.rr-field');
        const operatorSelect = row.querySelector('.rr-operator');
        const valueInput = row.querySelector('.rr-value-choice');
        const explicitSelect = row.querySelector('.rr-value-explicit');
        const folderSelect = row.querySelector('.rr-folder');
        const normalizedField = supportedFields.includes(String(rule.conditionField || '').toLowerCase())
            ? String(rule.conditionField).toLowerCase()
            : 'artist';

        enabledFolders.forEach(folder => {
            folderSelect.appendChild(new Option(String(folder.displayName || 'Folder'), String(folder.id ?? '')));
        });

        const refreshOperatorOptions = () => {
            const field = fieldSelect.value;
            const operators = resolveRoutingOperatorOptions(field);
            operatorSelect.innerHTML = '';
            operators.forEach(([value, label]) => {
                operatorSelect.appendChild(new Option(label, value));
            });
            const requestedOperator = String(rule.conditionOperator || '').toLowerCase();
            operatorSelect.value = operators.some(([value]) => value === requestedOperator)
                ? requestedOperator
                : operators[0][0];
            const explicit = field === 'explicit';
            valueInput.hidden = explicit;
            explicitSelect.hidden = !explicit;
        };

        fieldSelect.value = normalizedField;
        valueInput.value = String(rule.conditionValue || '');
        explicitSelect.value = String(rule.conditionOperator || '').toLowerCase() === 'is_false' ? 'is_false' : 'is_true';
        folderSelect.value = rule.destinationFolderId == null ? '' : String(rule.destinationFolderId);
        refreshOperatorOptions();
        fieldSelect.addEventListener('change', refreshOperatorOptions);
        row.querySelector('.routing-rule-remove')?.addEventListener('click', () => row.remove());
        return row;
    };

    (Array.isArray(currentRoutingRules) ? currentRoutingRules : []).forEach(rule => {
        rulesList.appendChild(createRuleRow(rule));
    });
    addRuleButton.addEventListener('click', () => {
        rulesList.appendChild(createRuleRow());
    });
    routingSection.appendChild(routingTitle);
    routingSection.appendChild(routingHelp);
    routingSection.appendChild(rulesList);
    routingSection.appendChild(addRuleButton);
    panel.appendChild(routingSection);

    const blockSection = document.createElement('div');
    blockSection.className = 'playlist-settings-section playlist-rule-section';
    const blockHeader = document.createElement('div');
    blockHeader.className = 'playlist-settings-title-row';
    const blockTitle = document.createElement('div');
    blockTitle.className = 'playlist-settings-section-title';
    blockTitle.textContent = 'Blocked track rules';
    const blockCount = document.createElement('span');
    blockCount.className = 'playlist-settings-rule-count';
    blockHeader.appendChild(blockTitle);
    blockHeader.appendChild(blockCount);
    const blockHelp = document.createElement('div');
    blockHelp.className = 'playlist-settings-help';
    blockHelp.textContent = 'Skip matching artist watchlist tracks before download.';
    const blockColumns = document.createElement('div');
    blockColumns.className = 'routing-rule-columns blocked-rule-columns';
    blockColumns.innerHTML = `
        <span>Field</span>
        <span>Match</span>
        <span>Value</span>
        <span></span>
    `;
    const blockRulesList = document.createElement('div');
    blockRulesList.className = 'routing-rules-list';
    const blockEmpty = document.createElement('div');
    blockEmpty.className = 'routing-rules-empty';
    blockEmpty.textContent = 'No blocked-track rules yet.';
    const refreshBlockState = () => {
        const count = blockRulesList.querySelectorAll('.block-rule-row').length;
        blockCount.textContent = count === 1 ? '1 rule' : `${count} rules`;
        blockEmpty.hidden = count > 0;
    };
    const createBlockRow = (rule = {}) => {
        const row = createRuleRow(rule);
        row.classList.add('block-rule-row');
        row.querySelector('.rr-field')?.classList.replace('rr-field', 'br-field');
        row.querySelector('.rr-operator')?.classList.replace('rr-operator', 'br-operator');
        row.querySelector('.rr-value-choice')?.classList.replace('rr-value-choice', 'br-value-choice');
        row.querySelector('.rr-value-explicit')?.classList.replace('rr-value-explicit', 'br-value-explicit');
        row.querySelector('.rr-folder')?.remove();
        row.querySelector('.routing-rule-remove')?.addEventListener('click', refreshBlockState);
        return row;
    };
    (Array.isArray(currentBlockRules) ? currentBlockRules : []).forEach(rule => {
        blockRulesList.appendChild(createBlockRow(rule));
    });
    const addBlockRuleButton = document.createElement('button');
    addBlockRuleButton.type = 'button';
    addBlockRuleButton.className = 'btn btn-secondary action-btn btn-sm routing-rules-add-btn';
    addBlockRuleButton.textContent = 'Add block rule';
    addBlockRuleButton.addEventListener('click', () => {
        blockRulesList.appendChild(createBlockRow());
        refreshBlockState();
    });
    blockSection.appendChild(blockHeader);
    blockSection.appendChild(blockHelp);
    blockSection.appendChild(blockColumns);
    blockSection.appendChild(blockRulesList);
    blockSection.appendChild(blockEmpty);
    blockSection.appendChild(addBlockRuleButton);
    panel.appendChild(blockSection);
    refreshBlockState();

    const confirmed = await globalThis.DeezSpoTag.ui.showModal({
        title: `Settings — ${artistName}`,
        message: '',
        allowHtml: false,
        dialogClass: 'is-resizable playlist-settings-modal',
        contentElement: panel,
        buttons: [
            {
                label: 'Save',
                value: 'save',
                primary: true,
                onClick: () => {
                    const selection = collectArtistWatchSelection(panel);
                    const validationError = validateArtistWatchSelection(selection)
                        || validatePlaylistSettingsPanel(rulesList, blockRulesList);
                    if (validationError) {
                        showToast(validationError, true);
                        return false;
                    }

                    return true;
                }
            },
            { label: 'Cancel', value: 'cancel' }
        ]
    });

    if (confirmed?.value !== 'save') {
        return null;
    }

    const destinationFolderOverride = folderSelect.value !== '';
    const destinationFolderId = folderSelect.value && folderSelect.value !== '__none' ? Number(folderSelect.value) : null;
    const {
        downloadDiscographyEnabled,
        watchedArtistAlbumGroup,
        watchArtistTopSongsEnabled,
        watchArtistLatestReleasesOnly
    } = collectArtistWatchSelection(panel);
    const preferredEngine = engineSelect.value || null;
    const downloadEngineOrder = preferredEngine === 'custom'
        ? collectWatchlistDownloadEngineOrder(panel)
        : null;
    const routingRules = collectPlaylistRoutingRules(rulesList);
    const blockRules = collectPlaylistBlockRules(blockRulesList);
    const downloadVariantMode = downloadModeSelect.value || null;
    const atmosDestinationFolderOverride = atmosFolderSelect.value !== '';
    const atmosDestinationFolderId = atmosFolderSelect.value && atmosFolderSelect.value !== '__none' ? Number(atmosFolderSelect.value) : null;
    const topSongsSyncMode = topSongsSyncSelect.value || 'mirror';

    await fetchJson(`/api/library/watchlist/${encodeURIComponent(artistId)}/preferences`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({
            destinationFolderId,
            destinationFolderOverride,
            watchedArtistAlbumGroup,
            watchArtistTopSongsEnabled,
            watchArtistLatestReleasesOnly,
            preferredEngine,
            downloadEngineOrder,
            routingRules,
            atmosDestinationFolderId,
            atmosDestinationFolderOverride,
            downloadVariantMode,
            topSongsSyncMode,
            downloadDiscographyEnabled,
            blockRules
        })
    });
    showToast('Artist settings saved.');
    return {
        folderId: destinationFolderId == null ? '' : String(destinationFolderId),
        destinationFolderOverride,
        groups: watchedArtistAlbumGroup,
        topSongs: watchArtistTopSongsEnabled,
        latest: watchArtistLatestReleasesOnly,
        preferredEngine: preferredEngine || '',
        downloadEngineOrder,
        routingRules,
        atmosFolderId: atmosDestinationFolderId == null ? '' : String(atmosDestinationFolderId),
        atmosDestinationFolderOverride,
        downloadVariantMode,
        topSongsSyncMode,
        downloadDiscography: downloadDiscographyEnabled,
        blockRules
    };
}

async function openSharedPlaylistArtworkPickerViaShared(source, sourceId, playlistName, options = {}) {
    const picker = globalThis.openSharedPlaylistArtworkPicker;
    if (typeof picker !== 'function') {
        showToast('Artwork picker unavailable.', true);
        return false;
    }
    return picker(source, sourceId, playlistName, options);
}

function toNonNegativeCount(value) {
    const parsed = Number(value);
    return Number.isFinite(parsed) && parsed > 0 ? Math.floor(parsed) : 0;
}

function resolvePlaylistWatchlistPresentation(item) {
    const sourceTrackCount = toNonNegativeCount(item.trackCount);
    const ignoredBlockedTrackCount = toNonNegativeCount(item.ignoredBlockedTrackCount);
    const totalTrackCount = Math.max(0, sourceTrackCount - ignoredBlockedTrackCount);
    const syncedTrackCount = Math.min(toNonNegativeCount(item.syncedTrackCount), totalTrackCount);
    const hasAuthoritativeIncompleteCount = item.incompleteTrackCount !== null
        && item.incompleteTrackCount !== undefined;
    const incompleteTrackCount = hasAuthoritativeIncompleteCount
        ? Math.min(toNonNegativeCount(item.incompleteTrackCount), totalTrackCount)
        : Math.max(0, totalTrackCount - syncedTrackCount);
    return {
        totalTrackCount,
        syncedTrackCount,
        ignoredBlockedTrackCount,
        incompleteTrackCount,
        reroutedTrackCount: toNonNegativeCount(item.reroutedTrackCount),
        reviewTrackCount: toNonNegativeCount(item.reviewTrackCount),
        missingTrackCount: toNonNegativeCount(item.missingTrackCount),
        mappingRetryCount: toNonNegativeCount(item.mappingRetryCount),
        blockedTrackCount: toNonNegativeCount(item.blockedTrackCount),
        failedTrackCount: toNonNegativeCount(item.failedTrackCount),
        hasIncompleteSync: incompleteTrackCount > 0 && totalTrackCount > syncedTrackCount,
        isDisabled: 'destinationFolderId' in item && !(Number(item.destinationFolderId) > 0)
    };
}

function formatPlaylistWatchlistSyncStatus(item) {
    if (item.trackCount === null || item.trackCount === undefined) return 'Target sync not checked';
    const counts = resolvePlaylistWatchlistPresentation(item);
    if (counts.totalTrackCount === 0) return 'No tracked tracks';
    const label = `Target sync: ${counts.syncedTrackCount}/${counts.totalTrackCount} synced`;
    return counts.incompleteTrackCount > 0 ? `${label} · ${counts.incompleteTrackCount} not synced` : label;
}

function isWithinLast24Hours(value) {
    if (!value) {
        return false;
    }

    const parsed = Date.parse(value);
    return Number.isFinite(parsed) && Date.now() - parsed < 24 * 3600 * 1000;
}

function renderPlaylistWatchlistStatusMessages(item, isActive = false) {
    // Transient status only. Per-server missing counts and not-targeted servers are
    // already covered by the artwork counters and the Files line, so they are not
    // repeated here. The queued message clears once those files are downloaded and
    // synced (queued count returns to zero) or after 24 hours; the artwork message
    // clears after 24 hours. Unmapped is carried only by its state-badge icon
    // (with the hover definition) — never repeated as a text line.
    const counts = resolvePlaylistWatchlistPresentation(item);
    if (counts.isDisabled) {
        return `<div class="watchlist-card-meta watchlist-card-statusmsg watchlist-card-statusmsg--disabled">Disabled — no destination folder</div>`;
    }

    const messages = [];
    if (isActive) {
        messages.push(`<div class="watchlist-card-meta watchlist-card-statusmsg watchlist-card-statusmsg--queued"><span class="watchlist-card-statusmsg-dot"></span>Checking playlist…</div>`);
    }
    const queued = toNonNegativeCount(item.queuedTrackCount);
    if (queued > 0 && (!item.queuedSinceUtc || isWithinLast24Hours(item.queuedSinceUtc))) {
        messages.push(`<div class="watchlist-card-meta watchlist-card-statusmsg watchlist-card-statusmsg--queued"><span class="watchlist-card-statusmsg-dot"></span>Changes detected — ${queued} ${queued === 1 ? 'file' : 'files'} queued</div>`);
    }

    if (isWithinLast24Hours(item.artworkChangedUtc)) {
        messages.push(`<div class="watchlist-card-meta watchlist-card-statusmsg watchlist-card-statusmsg--artwork"><span class="watchlist-card-statusmsg-dot"></span>Artwork changed</div>`);
    }

    return messages.join('');
}

function getWatchlistSourceCircuitPresentation(circuit, referenceUtc) {
    if (!circuit?.isOpen) return { isActive: false, label: '', detail: '' };
    const until = Date.parse(circuit.openUntilUtc);
    const reference = Date.parse(referenceUtc);
    const now = Number.isFinite(reference) ? reference : Date.now();
    const elapsed = Number.isFinite(until) && until <= now;
    const reason = String(circuit.reason || '').trim();
    if (elapsed) {
        return {
            isActive: false,
            label: 'Source cooldown elapsed; awaiting next check',
            detail: reason ? `Last source restriction: ${reason}` : ''
        };
    }
    return {
        isActive: true,
        label: 'Source cooling down',
        detail: [reason, Number.isFinite(until) ? `until ${formatRelativeTime(circuit.openUntilUtc)}` : '']
            .filter(Boolean).join(' • ')
    };
}

const playlistWatchlistTargetLabels = { plex: 'Plex', jellyfin: 'Jellyfin', navidrome: 'Navidrome' };
const playlistWatchlistTargetOrder = ['plex', 'jellyfin', 'navidrome'];

function getPlaylistWatchlistTargetCounts(item) {
    if (!Array.isArray(item?.targetSyncCounts)) {
        return null;
    }

    const counts = new Map();
    for (const entry of item.targetSyncCounts) {
        const target = String(entry?.targetService || '').trim().toLowerCase();
        if (target) {
            counts.set(target, toNonNegativeCount(entry.syncedTrackCount));
        }
    }

    return counts;
}

function getPlaylistWatchlistConfiguredTargets(item) {
    if (Array.isArray(item?.configuredTargets)) {
        return item.configuredTargets
            .map(target => String(target || '').trim().toLowerCase())
            .filter(Boolean);
    }

    const counts = getPlaylistWatchlistTargetCounts(item);
    return counts ? Array.from(counts.keys()) : [];
}

function renderPlaylistWatchlistTargetBadges(item, totalTrackCount) {
    const counts = getPlaylistWatchlistTargetCounts(item);
    if (!counts) {
        return null;
    }

    if (totalTrackCount <= 0) {
        return '';
    }

    const configured = new Set(getPlaylistWatchlistConfiguredTargets(item));
    const chips = [];
    for (const target of playlistWatchlistTargetOrder) {
        const label = playlistWatchlistTargetLabels[target];
        const icon = `<img class="playlist-watchlist-target-icon" src="/images/icons/${target}.png" alt="" loading="lazy" decoding="async" />`;
        // A counter shows only when the server is both currently logged in (same connected
        // determination the playlist target selection uses) and pointed at by this playlist.
        // Either condition failing means no chip at all.
        if (configured.has(target) && (!playlistWatchlistConnectedTargets || playlistWatchlistConnectedTargets.has(target))) {
            const synced = Math.min(counts.get(target) || 0, totalTrackCount);
            chips.push(`<span class="playlist-watchlist-target-badge" title="${label}: ${synced} of ${totalTrackCount} tracks synced">${icon}<span>${synced}/${totalTrackCount}</span></span>`);
        }
    }

    return chips.length
        ? `<div class="playlist-watchlist-target-badges"><div class="playlist-watchlist-target-track">${chips.join('')}</div></div>`
        : '';
}

function applyPlaylistWatchlistTargetBadgeOverflow(container) {
    if (!container?.querySelectorAll) {
        return;
    }

    container.querySelectorAll('.playlist-watchlist-target-badges').forEach(row => {
        const track = row.querySelector('.playlist-watchlist-target-track');
        if (!track) {
            return;
        }
        row.classList.remove('is-overflowing');
        row.style.removeProperty('--target-slide-distance');
        const overflow = Number(track.scrollWidth || 0) - Number(row.clientWidth || 0);
        if (overflow > 1) {
            row.classList.add('is-overflowing');
            row.style.setProperty('--target-slide-distance', `-${overflow}px`);
        }
    });
}

function renderPlaylistWatchlistSkeletonCards() {
    return Array.from({ length: 8 }, () => `<article class="watchlist-playlist-card-v2 watchlist-skeleton-card" aria-hidden="true"><div class="watchlist-card-art"><div class="watchlist-skeleton-block"></div></div><div class="watchlist-card-strip"><div class="watchlist-skeleton-line watchlist-skeleton-line--title"></div><div class="watchlist-skeleton-line watchlist-skeleton-line--meta"></div><div class="watchlist-skeleton-line watchlist-skeleton-line--meta short"></div></div></article>`).join('');
}

function buildWatchlistRuntimeHealthCards(runtime) {
    const esc = typeof escapeHtml === 'function' ? escapeHtml : (value => String(value ?? ''));
    if (!runtime) {
        return `<div class="watchlist-runtime-health">${buildWatchlistRuntimeHealthSummary(runtime).join(' • ')}</div>`;
    }

    const runtimeHealth = runtime.runtime || {};
    const claimHealth = runtime.claims || {};
    const syncJobHealth = runtime.targetSyncJobs || {};
    const scheduler = runtime.scheduler || {};
    const presentation = runtime.presentation || {};
    const clockOf = value => {
        if (!value) {
            return '—';
        }

        const parsed = new Date(value);
        return Number.isNaN(parsed.getTime())
            ? '—'
            : parsed.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit', hour12: false });
    };
    const row = (key, value, title = '') => `<div class="watchlist-summary-row"><span class="watchlist-summary-key">${key}</span><span class="watchlist-summary-value"${title ? ` title="${esc(title)}"` : ''}>${value}</span></div>`;
    const dot = kind => `<span class="watchlist-summary-dot watchlist-summary-dot--${kind}"></span>`;

    const workerState = String(runtimeHealth.workerState || '').trim().toLowerCase();
    const watchEnabled = runtime.watchEnabled !== false;
    let stateHtml;
    if (!watchEnabled) {
        // The State row respects the Settings preference: disabled means disabled,
        // whatever the last cycle's bookkeeping says.
        stateHtml = `${dot('bad')}Disabled`;
    } else if (workerState === 'failed') {
        stateHtml = `${dot('bad')}Failed${runtimeHealth.workerFailureStage ? ` (${esc(runtimeHealth.workerFailureStage)})` : ''}`;
    } else if (workerState === 'retrying') {
        stateHtml = `${dot('waiting')}Retrying`;
    } else if (workerState === 'stopped') {
        stateHtml = `${dot('bad')}Stopped`;
    } else if (runtimeHealth.isRunning) {
        stateHtml = `${dot('ok')}Running`;
    } else if (workerState === 'waiting' || runtimeHealth.lastCycleCompletedUtc || scheduler.cycleCompletedUtc) {
        stateHtml = `${dot('waiting')}Waiting`;
    } else {
        stateHtml = `${dot('waiting')}Not run yet`;
    }

    // After a restart the in-memory health resets, but the persisted scheduler/playlist rows
    // still describe the last completed cycle. Fall back to those so the cards are live
    // immediately instead of showing "Not run yet".
    const startedValue = runtimeHealth.lastCycleStartedUtc || scheduler.cycleStartedUtc;
    const completedValue = runtimeHealth.lastCycleCompletedUtc || scheduler.cycleCompletedUtc;
    const started = startedValue ? new Date(startedValue) : null;
    const completed = completedValue ? new Date(completedValue) : null;
    const formatDuration = (start, end) => {
        const totalSeconds = Math.max(0, Math.round((end - start) / 1000));
        if (totalSeconds < 60) {
            return `${totalSeconds} sec`;
        }

        const minutes = Math.floor(totalSeconds / 60);
        const seconds = totalSeconds % 60;
        if (minutes < 60) {
            return `${minutes}m ${String(seconds).padStart(2, '0')}s`;
        }

        return `${Math.floor(minutes / 60)}h ${minutes % 60}m`;
    };
    let lastRun = 'Not run yet';
    let lastRunTitle = '';
    if (completed && !Number.isNaN(completed.getTime())) {
        lastRun = clockOf(completedValue);
        lastRunTitle = formatRelativeTime(completedValue);
        if (started && !Number.isNaN(started.getTime()) && completed > started) {
            lastRun += ` · ${formatDuration(started, completed)}`;
        }
    }

    let nextRun = '—';
    if (!watchEnabled) {
        // Disabled: nothing is scheduled. Enabling from Settings starts the run.
        nextRun = 'Not scheduled';
    } else if (runtimeHealth.isRunning) {
        nextRun = 'After this run';
    } else if (scheduler.nextCycleUtc) {
        const next = new Date(scheduler.nextCycleUtc);
        if (!Number.isNaN(next.getTime())) {
            const remainingMs = next.getTime() - Date.now();
            if (remainingMs <= 0) {
                nextRun = 'Due now';
            } else {
                const totalMinutes = Math.max(1, Math.ceil(remainingMs / 60000));
                const hours = Math.floor(totalMinutes / 60);
                const minutes = totalMinutes % 60;
                nextRun = `in ${hours > 0 ? `${hours}h ${minutes}m` : `${minutes}m`}`;
            }
        }
    }

    const platforms = Array.isArray(runtime.platforms) ? runtime.platforms.filter(Boolean) : [];
    const checkedTotal = platforms.reduce((sum, platform) => sum + toNonNegativeCount(platform.totalPlaylists || platform.completed), 0);
    const checkedDone = platforms.reduce((sum, platform) => sum + toNonNegativeCount(platform.completed), 0);
    const checkedChanged = platforms.reduce((sum, platform) => sum + toNonNegativeCount(platform.changed) + toNonNegativeCount(platform.new), 0);
    const playlistsForFallback = Array.isArray(runtime.playlists) ? runtime.playlists : [];
    // Checked counts only playlists the cycle can actually check (destination folder
    // selected), and only those checked in the last completed cycle. Disabled
    // playlists checked months ago must not inflate either side of the fraction.
    const eligiblePlaylists = playlistsForFallback.filter(item =>
        !('destinationFolderId' in item) || Number(item.destinationFolderId) > 0);
    const lastCycleStartMs = Date.parse(scheduler.cycleStartedUtc || runtimeHealth.lastCycleStartedUtc || '');
    const isCheckedInLastCycle = item => {
        if (!item.lastCheckedUtc) {
            return false;
        }

        if (!Number.isFinite(lastCycleStartMs)) {
            return true;
        }

        const checkedMs = Date.parse(item.lastCheckedUtc);
        return Number.isFinite(checkedMs) && checkedMs >= lastCycleStartMs;
    };
    const fallbackCheckedDone = eligiblePlaylists.filter(isCheckedInLastCycle).length;
    // The change counts must describe the same state the playlist cards below show:
    // playlists with files queued (same 24h window as the card message) and artwork
    // changed within 24h. Deriving both from these playlist rows keeps the summary
    // and the cards in sync by construction; the cycle counters remain the fallback
    // for payloads that carry no playlist rows.
    const hasQueuedChange = item =>
        toNonNegativeCount(item.queuedTrackCount) > 0
        && (!item.queuedSinceUtc || isWithinLast24Hours(item.queuedSinceUtc));
    const hasArtworkChange = item => isWithinLast24Hours(item.artworkChangedUtc);
    const queuedChangePlaylists = eligiblePlaylists.filter(hasQueuedChange).length;
    const artworkChangePlaylists = eligiblePlaylists.filter(hasArtworkChange).length;
    // A playlist is "changed" when either card message below it would show a change:
    // files queued or artwork changed (same predicates and 24h window as the cards).
    // Counting the union here keeps Checked, Changes, and the cards in agreement —
    // Checked can never read "no changes" while a card shows a change or Changes
    // lists an artwork change.
    const changedPlaylists = eligiblePlaylists.filter(item =>
        hasQueuedChange(item) || hasArtworkChange(item)).length;
    const hasPlaylistChangeCounts = eligiblePlaylists.length > 0;

    const lastCycleTrackChanges = toNonNegativeCount(scheduler.lastCycleTrackChanges);
    const lastCycleArtworkChanges = toNonNegativeCount(scheduler.lastCycleArtworkChanges);
    const trackChanges = hasPlaylistChangeCounts
        ? queuedChangePlaylists
        : (runtimeHealth.isRunning && platforms.length ? checkedChanged : lastCycleTrackChanges);
    const artworkChanges = hasPlaylistChangeCounts ? artworkChangePlaylists : lastCycleArtworkChanges;
    // Without playlist rows, Checked falls back to the same counters the Changes row
    // displays, so the two summary rows cannot contradict each other either.
    const checkedChangedCount = hasPlaylistChangeCounts
        ? changedPlaylists
        : trackChanges + artworkChanges;
    const checkedChangedText = checkedChangedCount > 0 ? `${checkedChangedCount} changed` : 'no changes';
    const checked = checkedTotal > 0
        ? `${checkedDone}/${checkedTotal} · ${checkedChangedText}`
        : eligiblePlaylists.length
            ? `${fallbackCheckedDone}/${eligiblePlaylists.length} checked · ${checkedChangedText}`
            : '—';
    const changesText = !completedValue && !platforms.length && !hasPlaylistChangeCounts
        ? '—'
        : [
            trackChanges > 0 ? `${trackChanges} tracklist` : null,
            artworkChanges > 0 ? `${artworkChanges} artwork` : null
        ].filter(Boolean).join(' · ') || 'None detected';

    const cycleRows = [
        row('State', stateHtml),
        row('Last run', esc(lastRun), lastRunTitle),
        row('Next run', esc(nextRun)),
        row('Checked', esc(checked)),
        row('Changes', esc(changesText))
    ];
    if (runtimeHealth.workerLastError) {
        cycleRows.push(row('Last error', esc(String(runtimeHealth.workerLastError).slice(0, 48)), runtimeHealth.workerLastError));
    }

    const admissionReason = String(runtimeHealth.lastAdmissionBlockReason || '').trim();
    let admissionHtml;
    if (admissionReason) {
        const waitingMatch = admissionReason.match(/^Waiting for (\d+)/);
        const shortReason = waitingMatch
            ? /paused watchlist/i.test(admissionReason)
                ? `${waitingMatch[1]} paused watchlist`
                : `${waitingMatch[1]} watchlist downloading`
            : admissionReason.slice(0, 48);
        // The blocked count must read as the queue rows do: these are live queue
        // rows owning claims (queued/running/retry-waiting), not a claim guess.
        admissionHtml = `${dot('bad')}Blocked — ${esc(shortReason)}`;
    } else {
        admissionHtml = `${dot('ok')}Open`;
    }

    const jobRows = [];
    if (runtime?.queueStatusAvailable === false) {
        jobRows.push(row('Queue status', `${dot('bad')}Unavailable — persisted counts`));
    }

    jobRows.push(row('Download admission', admissionHtml, admissionReason));
    const syncJobParts = [];
    if (Number(syncJobHealth.due || 0) > 0) syncJobParts.push(`${Number(syncJobHealth.due)} due`);
    if (Number(syncJobHealth.processing || 0) > 0) syncJobParts.push(`${Number(syncJobHealth.processing)} processing`);
    if (Number(syncJobHealth.retryWaiting || 0) > 0) syncJobParts.push(`${Number(syncJobHealth.retryWaiting)} retry-waiting`);
    if (Number(syncJobHealth.blocked || 0) > 0) syncJobParts.push(`${Number(syncJobHealth.blocked)} blocked`);
    if (Number(syncJobHealth.waitingForSnapshot || 0) > 0) syncJobParts.push(`${Number(syncJobHealth.waitingForSnapshot)} waiting for snapshot`);
    const syncJobLastError = String(syncJobHealth.lastError || '').trim();
    const syncJobsValue = syncJobParts.length || syncJobLastError
        ? `${syncJobParts.join(' · ')}${syncJobHealth.oldestPendingUtc ? ` · oldest ${esc(formatRelativeTime(syncJobHealth.oldestPendingUtc))}` : ''}${syncJobLastError ? ` · ${esc(syncJobLastError.slice(0, 48))}` : ''}`
        : 'None';
    jobRows.push(row('Target sync requests', syncJobsValue, syncJobLastError));
    if (Number(runtimeHealth.lastRecoveredClaimCount || 0) > 0) {
        jobRows.push(row('Recovered claims', `${runtimeHealth.lastRecoveredClaimCount} stale`));
    }

    const orphaned = claimHealth.orphanedPending;
    jobRows.push(row('Pending claims', orphaned !== null && orphaned !== undefined
        ? `${orphaned} orphaned`
        : claimHealth.pending !== null && claimHealth.pending !== undefined
            ? `${claimHealth.pending} pending`
            : '—'));
    if (Number(syncJobHealth.repairRequired || 0) > 0) {
        jobRows.push(row('Sync requests awaiting retry', `${syncJobHealth.repairRequired}`));
    }

    const pendingRequests = Number(runtimeHealth.pendingReconciliationRequests || 0);
    jobRows.push(row('Reconciliation', pendingRequests > 0
        ? `${pendingRequests} waiting`
        : runtimeHealth.triggerPending
            ? 'Trigger queued'
            : 'None'));

    const sourceRows = platforms.length
        ? platforms.map(platform => {
            const label = String(platform.label || platform.source || '').trim();
            if (!label) {
                return '';
            }

            const phase = runtimeHealth.isRunning && !platform.completedUtc ? 'checking' : 'checked';
            const total = toNonNegativeCount(platform.totalPlaylists || platform.completed);
            const done = toNonNegativeCount(platform.completed);
            const when = platform.completedUtc ? ` · ${clockOf(platform.completedUtc)}` : '';
            return row(`${esc(label)} ${phase}`, `${done}/${total}${when}`);
        }).filter(Boolean).join('')
        : (() => {
            // Same definition as the Checked row above: enabled playlists only, and
            // checked within the last cycle. Disabled playlists checked months ago
            // must not inflate the per-source totals or masquerade as recent checks.
            const bySource = new Map();
            for (const item of eligiblePlaylists) {
                const key = String(item.source || '').trim().toLowerCase();
                if (!key) {
                    continue;
                }

                if (!bySource.has(key)) {
                    bySource.set(key, { total: 0, done: 0, latest: null });
                }

                const bucket = bySource.get(key);
                bucket.total++;
                if (isCheckedInLastCycle(item)) {
                    bucket.done++;
                    if (!bucket.latest || item.lastCheckedUtc > bucket.latest) {
                        bucket.latest = item.lastCheckedUtc;
                    }
                }
            }

            if (!bySource.size) {
                return row('Sources checked', '—');
            }

            const sourceLabels = { spotify: 'Spotify', boomplay: 'Boomplay', deezer: 'Deezer', apple: 'Apple Music', tidal: 'Tidal', qobuz: 'Qobuz', audiomack: 'Audiomack', ytmusic: 'YouTube Music' };
            return Array.from(bySource.entries())
                .sort((left, right) => left[0].localeCompare(right[0]))
                .map(([sourceKey, bucket]) => row(
                    `${esc(sourceLabels[sourceKey] || sourceKey)} checked`,
                    `${bucket.done}/${bucket.total}${bucket.latest ? ` · ${clockOf(bucket.latest)}` : ''}`))
                .join('');
        })();

    let lastSync = '—';
    if (syncJobHealth.lastError) {
        const appended = String(syncJobHealth.lastError).match(/Appended (\d+) track/);
        lastSync = appended ? `OK · appended ${appended[1]}` : String(syncJobHealth.lastError).slice(0, 44);
    }
    if (lastSync === '—' && syncJobHealth.lastSuccessUtc) {
        lastSync = clockOf(syncJobHealth.lastSuccessUtc);
    }

    const problemParts = [
        [presentation.missing, 'missing'],
        [presentation.mappingRetry, 'unmapped'],
        [presentation.blocked, 'blocked'],
        [presentation.failed, 'failed'],
        [presentation.review, 'review']
    ].filter(([count]) => Number(count || 0) > 0)
        .map(([count, label]) => `${count} ${label}`);

    const targetRows = [
        sourceRows,
        row('Last sync', esc(lastSync), syncJobHealth.lastError || ''),
        row('Problems', problemParts.length ? esc(problemParts.join(' · ')) : 'None')
    ].join('');

    return `<div class="watchlist-summary-grid">`
        + `<section class="watchlist-summary-card"><h3>Watchlist cycle</h3>${cycleRows.join('')}</section>`
        + `<section class="watchlist-summary-card"><h3>Downloads &amp; sync jobs</h3>${jobRows.join('')}</section>`
        + `<section class="watchlist-summary-card"><h3>Sources &amp; targets</h3>${targetRows}</section>`
        + `</div>`;
}

function getPlaylistWatchlistFilterState(item) {
    const counts = resolvePlaylistWatchlistPresentation(item);
    if (counts.isDisabled) {
        return 'waiting';
    }

    if (!counts.totalTrackCount) {
        return 'waiting';
    }

    const targetCounts = getPlaylistWatchlistTargetCounts(item);
    const configured = getPlaylistWatchlistConfiguredTargets(item);
    const fullySynced = targetCounts && configured.length
        ? configured.every(target => Math.min(targetCounts.get(target) || 0, counts.totalTrackCount) >= counts.totalTrackCount)
        : counts.syncedTrackCount >= counts.totalTrackCount;
    if (fullySynced) {
        return 'synced';
    }

    if (counts.blockedTrackCount > 0
        || counts.failedTrackCount > 0
        || counts.reviewTrackCount > 0
        || counts.mappingRetryCount > 0
        || counts.missingTrackCount > 0
        || Number(item.consecutiveFailures || 0) > 0) {
        return 'attention';
    }

    return 'waiting';
}

function refreshPlaylistWatchlistSourceFilter(items) {
    const container = document.getElementById('playlistWatchlistSourcePills');
    if (!container) {
        return;
    }

    const current = container.querySelector('.soundtrack-pill.is-active')?.dataset?.watchlistSourceFilter || 'all';
    const sources = Array.from(new Set(
        (Array.isArray(items) ? items : [])
            .map(item => String(item.source || '').trim().toLowerCase())
            .filter(Boolean)
    )).sort();
    const labels = { spotify: 'Spotify', boomplay: 'Boomplay', deezer: 'Deezer', apple: 'Apple Music', tidal: 'Tidal', ytmusic: 'YouTube Music', audiomack: 'Audiomack' };
    const icons = { spotify: 'spotify.png', boomplay: 'boomplay.png', deezer: 'deezer.png', apple: 'applemusic-dark.png', tidal: 'tidal.png', ytmusic: 'youtube-music.png', audiomack: 'audiomack.png' };
    const active = sources.includes(current) ? current : 'all';
    container.innerHTML = `<button type="button" class="soundtrack-pill watchlist-filter-button${active === 'all' ? ' is-active' : ''}" data-watchlist-source-filter="all" aria-pressed="${active === 'all'}">All sources</button>`
        + sources.map(source => {
            const isApple = source === 'apple';
            const appleIconSrc = globalThis.DeezSpoTag?.resolvePlatformIcon?.('applemusic', '/images/icons/applemusic-dark.png') || '/images/icons/applemusic-dark.png';
            const icon = icons[source]
                ? `<img class="watchlist-filter-source-icon" src="${isApple ? appleIconSrc : `/images/icons/${icons[source]}`}"${isApple ? ' data-platform-icon="applemusic"' : ''} alt="" aria-hidden="true">`
                : '';
            return `<button type="button" class="soundtrack-pill watchlist-filter-button${source === active ? ' is-active' : ''}" data-watchlist-source-filter="${escapeHtml(source)}" aria-pressed="${source === active}">${icon}${escapeHtml(labels[source] || source)}</button>`;
        }).join('');
}

function applyPlaylistWatchlistFilters() {
    const container = document.getElementById('playlistWatchlistContainer');
    if (!container) {
        return;
    }

    const searchInput = document.getElementById('playlistWatchlistSearchInput');
    const query = searchInput ? searchInput.value.trim().toLowerCase() : '';
    const activeSourcePill = typeof document.querySelector === 'function'
        ? document.querySelector('#playlistWatchlistSourcePills .soundtrack-pill.is-active')
        : null;
    const source = activeSourcePill?.dataset?.watchlistSourceFilter || 'all';
    const activeChip = typeof document.querySelector === 'function'
        ? document.querySelector('.watchlist-filter-chips .soundtrack-pill.is-active')
        : null;
    const filter = activeChip?.dataset?.watchlistFilter || 'all';
    // Reordering a filtered list would move cards the user cannot see, so drag (and the
    // keyboard move actions) are refused until the filter is cleared.
    const reorderDisabled = Boolean(query) || source !== 'all' || filter !== 'all';
    if (container.dataset) {
        container.dataset.reorderDisabled = reorderDisabled ? 'true' : 'false';
    }
    let visible = 0;
    let total = 0;
    container.querySelectorAll('.watchlist-playlist-card-v2').forEach(card => {
        const isManual = card.hasAttribute('data-manual-unavailable-card');
        const name = (card.querySelector('.watchlist-card-name')?.textContent || '').toLowerCase();
        let show;
        if (isManual) {
            show = filter === 'all' && source === 'all' && (!query || name.includes(query));
        } else {
            total++;
            const state = card.getAttribute('data-watchlist-filter-state') || 'waiting';
            const cardSource = card.getAttribute('data-watchlist-source') || '';
            show = (filter === 'all'
                || (filter === 'not-synced' && state !== 'synced')
                || (filter === 'attention' && state === 'attention')
                || (filter === 'synced' && state === 'synced'))
                && (source === 'all' || cardSource === source)
                && (!query || name.includes(query));
            if (show) {
                visible++;
            }
        }

        card.style.display = show ? '' : 'none';
        card.draggable = !reorderDisabled;
    });
    const count = document.getElementById('playlistWatchlistFilterCount');
    if (count) {
        count.textContent = total ? `Showing ${visible} of ${total} playlists` : '';
    }
}

function bindPlaylistWatchlistFilters() {
    const row = document.querySelector('.watchlist-filter-row');
    if (!row || row.dataset.filtersBound === 'true') {
        return;
    }

    row.dataset.filtersBound = 'true';
    document.getElementById('playlistWatchlistSearchInput')
        ?.addEventListener('input', () => applyPlaylistWatchlistFilters());
    row.querySelectorAll('[data-watchlist-filter]').forEach(chip => {
        chip.addEventListener('click', () => {
            row.querySelectorAll('[data-watchlist-filter]').forEach(other => {
                other.classList.toggle('is-active', other === chip);
                other.setAttribute('aria-pressed', String(other === chip));
            });
            applyPlaylistWatchlistFilters();
        });
    });
    document.getElementById('playlistWatchlistSourcePills')
        ?.addEventListener('click', event => {
            const chip = event.target.closest('[data-watchlist-source-filter]');
            if (!chip) {
                return;
            }

            row.querySelectorAll('#playlistWatchlistSourcePills .soundtrack-pill').forEach(other => {
                other.classList.toggle('is-active', other === chip);
                other.setAttribute('aria-pressed', String(other === chip));
            });
            applyPlaylistWatchlistFilters();
        });
}

function renderPlaylistWatchlistPresentationBadges(item) {
    const {
        totalTrackCount,
        syncedTrackCount,
        ignoredBlockedTrackCount,
        reroutedTrackCount,
        reviewTrackCount,
        missingTrackCount,
        mappingRetryCount,
        blockedTrackCount,
        failedTrackCount,
        hasIncompleteSync,
        isDisabled
    } = resolvePlaylistWatchlistPresentation(item);
    // Central enable/disable gate: a disabled playlist (no destination folder)
    // renders no counters and no state badges at all.
    if (isDisabled) {
        return '';
    }
    const targetBadges = renderPlaylistWatchlistTargetBadges(item, totalTrackCount);
    const syncBadge = targetBadges !== null
        ? targetBadges
        : (hasIncompleteSync ? renderPlaylistWatchlistSyncBadge(syncedTrackCount, totalTrackCount) : '');
    const stateBadges = [
        renderPlaylistWatchlistStateBadge(reviewTrackCount, 'review', 'track requiring review — identity not confirmed', 'tracks requiring review — identity not confirmed', 'fa-magnifying-glass'),
        renderPlaylistWatchlistStateBadge(missingTrackCount, 'missing', 'missing downloadable track', 'missing downloadable tracks', 'fa-download'),
        renderPlaylistWatchlistStateBadge(mappingRetryCount, 'mapping-retry', 'unmapped track — cannot be downloaded until mapped', 'unmapped tracks — cannot be downloaded until mapped', 'fa-link-slash'),
        renderPlaylistWatchlistStateBadge(blockedTrackCount, 'blocked', 'blocked track', 'blocked tracks', 'fa-ban'),
        renderPlaylistWatchlistStateBadge(Math.max(0, ignoredBlockedTrackCount - blockedTrackCount), 'ignored', 'ignored track — excluded from download and sync', 'ignored tracks — excluded from download and sync', 'fa-eye-slash'),
        renderPlaylistWatchlistStateBadge(failedTrackCount, 'failed', 'failed track', 'failed tracks', 'fa-triangle-exclamation'),
        renderPlaylistWatchlistStateBadge(reroutedTrackCount, 'rerouted', 'rerouted track', 'rerouted tracks', 'fa-route')
    ].filter(Boolean).join('');

    if (!syncBadge && !stateBadges) {
        return '';
    }

    const stateBadgeGroup = stateBadges ? `<div class="playlist-watchlist-state-badges">${stateBadges}</div>` : '';
    return `${syncBadge}${stateBadgeGroup}`;
}

function renderPlaylistWatchlistSyncBadge(syncedTrackCount, totalTrackCount) {
    const label = `${syncedTrackCount}/${totalTrackCount}`;
    return `<div class="library-badge library-badge--partial playlist-watchlist-sync-badge" title="Target sync: ${label} tracks. Incomplete is not the same as missing downloads.">${escapeHtml(label)}</div>`;
}

function renderPlaylistWatchlistStateBadge(count, state, singularLabel, pluralLabel, icon) {
    if (count <= 0) {
        return '';
    }

    // The hover text is the symbol's definition: count + what the state means.
    // Rendered by CSS from data-definition (the badge row itself is pointer-events
    // transparent so card clicks pass through; the badge re-enables them for hover).
    const label = count === 1 ? singularLabel : pluralLabel;
    const definition = `${count} ${label}`;
    return `<span class="playlist-watchlist-state-badge playlist-watchlist-state-badge--${state}" role="img" aria-label="${escapeHtml(definition)}" data-definition="${escapeHtml(definition)}"><i class="fa-solid ${icon}"></i></span>`;
}

function renderPlaylistWatchlistPriorityBadge(priorityNumber) {
    return `<div class="playlist-watchlist-priority-badge" title="Sync priority ${priorityNumber}">${escapeHtml(String(priorityNumber))}</div>`;
}

function isPlaylistWatchlistPaneActiveForRefresh() {
    const watchlistPane = document.getElementById('watchlist-content');
    const playlistPane = document.getElementById('watchlist-playlists-content');
    return Boolean(
        playlistPane
        && (playlistPane.classList.contains('active') || playlistPane.classList.contains('show'))
        && (!watchlistPane || watchlistPane.classList.contains('active') || watchlistPane.classList.contains('show')));
}

const WATCHLIST_RUNTIME_REFRESH_INTERVAL_MS = 10000;
let playlistWatchlistRuntimeRefreshTimerId = null;
let playlistWatchlistRuntimeRefreshInFlight = false;

function bindPlaylistWatchlistRealtimeRefresh() {
    if (globalThis.__deezspotagPlaylistWatchlistRealtimeRefreshBound === true) {
        return;
    }

    globalThis.__deezspotagPlaylistWatchlistRealtimeRefreshBound = true;
    globalThis.addEventListener('deezspotag:watchlist-updated', () => {
        const playlistContainer = document.getElementById('playlistWatchlistContainer');
        if (playlistContainer) {
            if (isPlaylistWatchlistPaneActiveForRefresh()) {
                void loadPlaylistWatchlist();
            } else {
                playlistContainer.dataset.stale = 'true';
            }
        }

        const artistContainer = document.getElementById('watchlistContainer');
        if (artistContainer) {
            if (isArtistWatchlistPaneActiveForRefresh()) {
                void loadWatchlist();
            } else {
                artistContainer.dataset.stale = 'true';
            }
        }
    });
}

function setsHaveSameValues(left, right) {
    if (!left || !right) {
        return left === right;
    }
    if (left.size !== right.size) {
        return false;
    }
    for (const value of left) {
        if (!right.has(value)) {
            return false;
        }
    }
    return true;
}

async function refreshPlaylistWatchlistRuntimeCards() {
    if (playlistWatchlistRuntimeRefreshInFlight || document.hidden || !isPlaylistWatchlistPaneActiveForRefresh()) {
        return;
    }

    const container = document.getElementById('playlistWatchlistContainer');
    const findRuntimeCards = () => container?.querySelector?.('.watchlist-summary-grid')
        || container?.querySelector?.('.watchlist-runtime-health');
    if (!container || typeof container.querySelector !== 'function') {
        return;
    }

    if (!findRuntimeCards()) {
        if (container.dataset.loadState === 'ready') {
            // A ready container without runtime cards is the empty watchlist. Reloading the
            // whole page every poll would hammer the server without anything new to show.
            return;
        }

        // The initial load failed outright (e.g. the app was restarting and rendered only the
        // empty state). Reload in full so the page recovers on its own once the app is
        // reachable again, instead of waiting for a manual refresh.
        if (!playlistWatchlistLoadPromise) {
            void loadPlaylistWatchlist();
        }

        return;
    }

    playlistWatchlistRuntimeRefreshInFlight = true;
    try {
        const runtime = await fetchJson('/api/library/playlists/watch-runtime').catch(() => null);
        if (!runtime) {
            return;
        }

        if (Array.isArray(runtime.connectedTargets)) {
            const nextConnectedTargets = new Set(
                runtime.connectedTargets.map(target => String(target || '').trim().toLowerCase()));
            const connectedTargetsChanged = !setsHaveSameValues(nextConnectedTargets, playlistWatchlistConnectedTargets);
            playlistWatchlistConnectedTargets = nextConnectedTargets;
            if (connectedTargetsChanged) {
                // The per-target chips are rendered into the cards, so a changed connected set
                // needs a fresh card render rather than only new runtime numbers.
                void loadPlaylistWatchlist();
                return;
            }
        }

        const grid = findRuntimeCards();
        if (grid) {
            grid.outerHTML = buildWatchlistRuntimeHealthCards(runtime);
        }
    } finally {
        playlistWatchlistRuntimeRefreshInFlight = false;
    }
}

function startPlaylistWatchlistRuntimeRefresh() {
    if (playlistWatchlistRuntimeRefreshTimerId !== null) {
        return;
    }

    const timerId = globalThis.setInterval(() => { void refreshPlaylistWatchlistRuntimeCards(); }, WATCHLIST_RUNTIME_REFRESH_INTERVAL_MS);
    timerId?.unref?.();
    playlistWatchlistRuntimeRefreshTimerId = timerId;
}

function stopPlaylistWatchlistRuntimeRefresh() {
    if (playlistWatchlistRuntimeRefreshTimerId === null) {
        return;
    }

    globalThis.clearInterval(playlistWatchlistRuntimeRefreshTimerId);
    playlistWatchlistRuntimeRefreshTimerId = null;
}

function syncPlaylistWatchlistRuntimeRefreshState() {
    if (!document.hidden && isPlaylistWatchlistPaneActiveForRefresh()) {
        startPlaylistWatchlistRuntimeRefresh();
        return;
    }

    stopPlaylistWatchlistRuntimeRefresh();
}

if (typeof document !== 'undefined' && typeof document.addEventListener === 'function'
    && globalThis.__deezspotagWatchlistRuntimeRefreshBound !== true) {
    globalThis.__deezspotagWatchlistRuntimeRefreshBound = true;
    document.addEventListener('visibilitychange', () => syncPlaylistWatchlistRuntimeRefreshState());
}

function refreshPlaylistWatchlistPriorityBadges(container) {
    let priorityNumber = 0;
    container.querySelectorAll('.watchlist-playlist-card-v2[data-playlist-source][data-playlist-id]').forEach(card => {
        const badge = card.querySelector('.playlist-watchlist-priority-badge');
        if (!badge) {
            // Disabled playlists render no badge; they must not consume a priority number.
            return;
        }

        priorityNumber++;
        badge.textContent = String(priorityNumber);
        badge.title = `Sync priority ${priorityNumber}`;
    });
}

function refreshPlaylistWatchlistAfterRemoval(container) {
    refreshPlaylistWatchlistPriorityBadges(container);
    const remainingItems = Array.from(container.querySelectorAll('.watchlist-playlist-card-v2[data-playlist-source][data-playlist-id]'))
        .map(card => ({ source: card.dataset.watchlistSource || card.dataset.playlistSource || '' }))
        .filter(item => item.source);
    refreshPlaylistWatchlistSourceFilter(remainingItems);
    applyPlaylistWatchlistFilters();
    return remainingItems;
}

function collectPlaylistWatchlistPriorityOrder(container) {
    return Array.from(container.querySelectorAll('.watchlist-playlist-card-v2[data-playlist-source][data-playlist-id]'))
        .map(card => ({
            source: card.dataset.playlistSource || '',
            sourceId: card.dataset.playlistId || ''
        }))
        .filter(item => item.source && item.sourceId);
}

async function savePlaylistWatchlistPriorityOrder(container) {
    const order = collectPlaylistWatchlistPriorityOrder(container);
    if (order.length === 0) {
        return;
    }

    await fetchJson('/api/library/playlists/priority-order', {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(order)
    });
}

function bindPlaylistWatchlistDragOrdering(container) {
    let draggedCard = null;
    let dragMoved = false;

    container.querySelectorAll('.watchlist-playlist-card-v2[data-playlist-source][data-playlist-id]').forEach(card => {
        card.addEventListener('dragstart', (event) => {
            if (container.dataset.reorderDisabled === 'true' || card.draggable === false) {
                // Dragging a filtered list would silently reorder cards the user cannot see.
                event.preventDefault();
                return;
            }
            draggedCard = card;
            dragMoved = false;
            card.classList.add('is-dragging');
            if (event.dataTransfer) {
                event.dataTransfer.effectAllowed = 'move';
                event.dataTransfer.setData('text/plain', card.dataset.playlistId || '');
            }
        });

        card.addEventListener('dragend', async () => {
            const moved = dragMoved;
            card.classList.remove('is-dragging');
            draggedCard = null;
            dragMoved = false;
            if (!moved) {
                return;
            }

            refreshPlaylistWatchlistPriorityBadges(container);
            try {
                await savePlaylistWatchlistPriorityOrder(container);
                showToast('Playlist sync priority updated.');
            } catch (error) {
                showToast(`Priority update failed: ${error.message}`, true);
                await refreshAfterSuccessfulAction(() => loadPlaylistWatchlist(), 'playlist watchlist');
            }
        });
    });

    container.ondragover = (event) => {
        if (!draggedCard || container.dataset.reorderDisabled === 'true') {
            return;
        }

        const target = event.target.closest('.watchlist-playlist-card-v2[data-playlist-source][data-playlist-id]');
        if (!target || target === draggedCard || !container.contains(target)) {
            return;
        }

        event.preventDefault();
        const rect = target.getBoundingClientRect();
        const afterTarget = event.clientY > rect.top + rect.height / 2
            || (event.clientY >= rect.top && event.clientY <= rect.bottom && event.clientX > rect.left + rect.width / 2);
        container.insertBefore(draggedCard, afterTarget ? target.nextSibling : target);
        dragMoved = true;
    };
}

// Keyboard/touch path for reordering: the menu buttons work without a drag gesture. Hidden
// cards are never skipped over, because the action is refused while filters are active.
async function movePlaylistWatchlistCard(container, button, direction) {
    if (direction !== 'up' && direction !== 'down') {
        return false;
    }
    if (container.dataset.reorderDisabled === 'true') {
        showToast('Clear the filters before reordering playlists.', true);
        return false;
    }

    const card = button?.closest?.('.watchlist-playlist-card-v2');
    const cards = Array.from(container.querySelectorAll('.watchlist-playlist-card-v2[data-playlist-source][data-playlist-id]'));
    const index = cards.indexOf(card);
    const swapIndex = direction === 'up' ? index - 1 : index + 1;
    if (index < 0 || swapIndex < 0 || swapIndex >= cards.length) {
        return false;
    }

    const swapWith = cards[swapIndex];
    if (direction === 'up') {
        container.insertBefore(card, swapWith);
    } else {
        container.insertBefore(swapWith, card);
    }
    refreshPlaylistWatchlistPriorityBadges(container);
    try {
        await savePlaylistWatchlistPriorityOrder(container);
        showToast('Playlist sync priority updated.');
    } catch (error) {
        showToast(`Priority update failed: ${error.message}`, true);
        await refreshAfterSuccessfulAction(() => loadPlaylistWatchlist(), 'playlist watchlist');
    }
    return true;
}

let playlistWatchlistLoadPromise = null;
let playlistWatchlistRefreshQueued = false;
let playlistWatchlistAbortController = null;
let playlistWatchlistConnectedTargets = null;
// Keys ("source:sourceId") of playlists that still exist on the server. Local preference
// entries outside this set are stale and must never be posted (the batch save is all-or-nothing).
let monitoredPlaylistPreferenceKeys = null;

if (typeof globalThis.addEventListener === 'function') {
    globalThis.addEventListener('pagehide', () => {
        playlistWatchlistAbortController?.abort();
        stopPlaylistWatchlistRuntimeRefresh();
    });
}

function loadPlaylistWatchlist() {
    if (playlistWatchlistLoadPromise) {
        playlistWatchlistRefreshQueued = true;
        return playlistWatchlistLoadPromise;
    }

    playlistWatchlistAbortController = new AbortController();
    const signal = playlistWatchlistAbortController.signal;
    playlistWatchlistLoadPromise = loadPlaylistWatchlistCore(signal).finally(() => {
        playlistWatchlistLoadPromise = null;
        playlistWatchlistAbortController = null;
        if (playlistWatchlistRefreshQueued) {
            playlistWatchlistRefreshQueued = false;
            const container = document.getElementById('playlistWatchlistContainer');
            if (isPlaylistWatchlistPaneActiveForRefresh()) {
                void loadPlaylistWatchlist();
            } else if (container) {
                container.dataset.stale = 'true';
            }
        }

        if (typeof syncPlaylistWatchlistRuntimeRefreshState === 'function') {
            syncPlaylistWatchlistRuntimeRefreshState();
        }
    });
    return playlistWatchlistLoadPromise;
}

// NOSONAR - preserves end-to-end watchlist rendering/binding flow in one place to avoid UI wiring regressions.
async function loadPlaylistWatchlistCore(signal) {
    const container = document.getElementById('playlistWatchlistContainer');
    if (!container) return;
    container.dataset.loadState = 'loading';
    container.ondragover = null;
    container.innerHTML = renderPlaylistWatchlistSkeletonCards();
    const mergeButton = document.getElementById('mergePlaylistWatchlistBtn');
    const resetRuntimeButton = document.getElementById('resetPlaylistWatchlistRuntimeBtn');
    if (mergeButton) {
        mergeButton.disabled = true;
        mergeButton.onclick = null;
    }
    if (resetRuntimeButton) {
        resetRuntimeButton.disabled = true;
        resetRuntimeButton.onclick = null;
    }
    try {
        // Folders and the runtime payload load in parallel; the (slow) runtime response no
        // longer waits for the folders response first.
        const foldersPromise = (async () => {
            if (Array.isArray(libraryState.folders) && libraryState.folders.length) {
                return;
            }

            try {
                const folders = await fetchJson('/api/library/folders?downloadOnly=true&contentType=music', { signal });
                libraryState.folders = Array.isArray(folders)
                    ? folders.map(normalizeFolderConversionState)
                    : [];
            } catch {
                libraryState.folders = [];
            }
        })();
        const [runtime, manualUnavailable] = await Promise.all([
            fetchJson('/api/library/playlists/watch-runtime', { signal }).catch(() => null),
            fetchJson('/api/library/playlists/manual-unavailable/summary', { signal }).catch(() => null)
        ]);
        await foldersPromise;
        if (signal.aborted) return;
        if (Array.isArray(runtime?.connectedTargets)) {
            playlistWatchlistConnectedTargets = new Set(
                runtime.connectedTargets.map(target => String(target || '').trim().toLowerCase()));
        }
        let items = Array.isArray(runtime?.playlists) ? runtime.playlists : null;
        if (items === null) {
            // No catch: a failed fallback is unknown, not an empty watchlist, and the
            // outer handler renders it as an error instead of "No monitored playlists".
            const itemsRaw = await fetchJson('/api/library/playlists', { signal });
            items = Array.isArray(itemsRaw) ? itemsRaw : [];
        }
        // The monitored list is authoritative for which cached preferences may be sent back.
        setMonitoredPlaylistPreferenceKeys(items);
        let manualUnavailableCount = Number(manualUnavailable?.count);
        if (!Number.isFinite(manualUnavailableCount)) {
            const fullManualUnavailable = await fetchJson('/api/library/playlists/manual-unavailable', { signal }).catch(() => null);
            const tracks = Array.isArray(fullManualUnavailable?.tracks) ? fullManualUnavailable.tracks : [];
            manualUnavailableCount = Number(fullManualUnavailable?.count ?? tracks.length);
            manualUnavailable = fullManualUnavailable;
        }
        const hasManualUnavailable = manualUnavailableCount > 0;
        if (items.length === 0 && !hasManualUnavailable) {
            container.innerHTML = '<div class="watchlist-empty-state">No monitored playlists yet.</div>';
            container.dataset.loadState = 'ready';
            container.dataset.stale = 'false';
            // The filter UI is a projection of the card list: an empty list must not leave
            // pills or a count from the previous render behind.
            refreshPlaylistWatchlistSourceFilter([]);
            applyPlaylistWatchlistFilters();
            return;
        }

        const activeSource = runtime?.scheduler?.activeSource
            ? String(runtime.scheduler.activeSource).trim().toLowerCase()
            : '';
        const activeSourceId = runtime?.scheduler?.activeSourceId
            ? String(runtime.scheduler.activeSourceId).trim()
            : '';
        const openCircuits = runtime?.circuits?.filter(circuit => circuit?.isOpen) ?? [];
        const circuitBySource = new Map(
            openCircuits
                .map(circuit => [String(circuit.source || '').trim().toLowerCase(), circuit])
                .filter(entry => Boolean(entry[0]))
        );
        const runtimeHealthHtml = buildWatchlistRuntimeHealthCards(runtime);
        if (mergeButton) {
            mergeButton.disabled = items.length < 2;
            mergeButton.onclick = async () => {
                await openPlaylistMergePanel(items);
            };
        }
        if (resetRuntimeButton) {
            resetRuntimeButton.disabled = items.length === 0;
            resetRuntimeButton.onclick = async (event) => {
                event?.preventDefault?.();
                event?.stopPropagation?.();
                try {
                    const confirmed = await confirmWithAppUi(
                        'Reset watchlist runtime state for all monitored playlists and trigger a fresh run?',
                        { title: 'Reset Watchlist Runtime', okText: 'Reset Runtime' });
                    if (!confirmed) {
                        return;
                    }
                    resetRuntimeButton.disabled = true;
                    try {
                        try {
                            const result = await fetchJson('/api/library/playlists/reset-runtime', { method: 'POST' });
                            showToast(`Watchlist runtime reset (${result?.playlistsReset || 0} playlists).`);
                        } catch (error) {
                            showToast(`Runtime reset failed: ${error.message}`, true);
                            return;
                        }
                        await refreshAfterSuccessfulAction(() => loadPlaylistWatchlist(), 'playlist watchlist');
                    } finally {
                        resetRuntimeButton.disabled = false;
                    }
                } catch (error) {
                    showToast(`Failed to open confirmation dialog: ${error?.message || 'Unknown error'}`, true);
                }
            };
        }

        const playlistPrefsPromise = hydratePlaylistPreferences();

        const manualUnavailableCard = hasManualUnavailable
            ? renderManualUnavailablePlaylistCard(manualUnavailableCount, manualUnavailable?.imageUrl)
            : '';

        container.innerHTML = runtimeHealthHtml + items.map((item, index) => {
            const imageUrl = toSafeHttpUrl(item.imageUrl || '');
            const artContent = imageUrl
                ? `<img src="${escapeHtml(imageUrl)}" alt="${escapeHtml(item.name)}" loading="lazy" decoding="async" />`
                : `<div class="watchlist-card-art-placeholder"><i class="fa-solid fa-list-music"></i></div>`;
            const presentationBadges = renderPlaylistWatchlistPresentationBadges(item);
            const presentation = resolvePlaylistWatchlistPresentation(item);
            const priorityBadge = presentation.isDisabled ? '' : renderPlaylistWatchlistPriorityBadge(index + 1);
            const source = String(item.source || '').trim().toLowerCase();
            const sourceId = String(item.sourceId || '').trim();
            const isActive = runtime?.runtime?.isRunning === true
                && activeSource && activeSourceId && source === activeSource && sourceId === activeSourceId;
            const circuit = getWatchlistSourceCircuitPresentation(circuitBySource.get(source), runtime?.utcNow);
            const statusMessages = renderPlaylistWatchlistStatusMessages(item, isActive);
            const circuitMeta = circuit.detail;
            return `<div class="watchlist-playlist-card-v2" draggable="true" data-playlist-source="${escapeHtml(item.source)}" data-playlist-id="${escapeHtml(item.sourceId)}" data-playlist-track-count="${escapeHtml(String(item.trackCount ?? ''))}" data-watchlist-source="${escapeHtml(source)}" data-watchlist-filter-state="${escapeHtml(getPlaylistWatchlistFilterState(item))}">
                <button class="watchlist-card-art" type="button"
                    data-playlist-open="${escapeHtml(item.sourceId)}"
                    data-playlist-source="${escapeHtml(item.source)}">
                    ${artContent}
                    ${priorityBadge}
                    <div class="playlist-watchlist-presentation-slot">${presentationBadges}</div>
                </button>
                <div class="watchlist-action-menu watchlist-action-menu--hover">
                    <button class="watchlist-kebab-btn" type="button" title="Actions" aria-label="Actions for ${escapeHtml(item.name || 'playlist')}" aria-haspopup="menu" aria-controls="playlist-watchlist-menu-${index}" data-playlist-menu-toggle="${escapeHtml(item.source)}" data-playlist-id="${escapeHtml(item.sourceId)}" aria-expanded="false">
                        <i class="fa-solid fa-ellipsis-vertical"></i>
                    </button>
                    <div class="watchlist-action-dropdown watchlist-action-dropdown--hover" id="playlist-watchlist-menu-${index}" role="menu" data-playlist-menu="${escapeHtml(item.source)}" data-playlist-id="${escapeHtml(item.sourceId)}" hidden>
                        ${renderSharedPlaylistActions({
                            actionAttribute: 'data-playlist-action',
                            source: item.source,
                            sourceId: item.sourceId,
                            name: item.name
                        })}
                        ${renderPlaylistReorderActions(item)}
                    </div>
                </div>
                <div class="watchlist-card-strip">
                    <div class="watchlist-card-name">${escapeHtml(item.name)}</div>
                    ${statusMessages}
                    ${!presentation.isDisabled && circuit.label ? `<div class="watchlist-card-meta">${escapeHtml(circuit.label)}</div>` : ''}
                    ${!presentation.isDisabled && circuitMeta ? `<div class="watchlist-card-meta">${escapeHtml(circuitMeta)}</div>` : ''}
                </div>
            </div>`;
        }).join('') + manualUnavailableCard;

        // Three connected servers cannot always fit the counter row. Slide the row when it
        // overflows instead of hiding it or clipping a badge; fitting rows stay static.
        applyPlaylistWatchlistTargetBadgeOverflow(container);

        refreshPlaylistWatchlistSourceFilter(items);
        applyPlaylistWatchlistFilters();

        bindPlaylistWatchlistDragOrdering(container);
        container.querySelectorAll('[data-playlist-move]').forEach(button => {
            button.addEventListener('click', () => {
                void movePlaylistWatchlistCard(container, button, button.dataset.playlistMove || '');
            });
        });
        container.querySelectorAll('[data-artist-menu] .dropdown-item, [data-playlist-menu] .dropdown-item')
            .forEach(item => item.setAttribute('role', 'menuitem'));

        container.querySelectorAll('[data-playlist-open]').forEach(button => {
            button.addEventListener('click', () => {
                const sourceId = button.dataset.playlistOpen;
                const source = button.dataset.playlistSource || 'deezer';
                navigateToPlaylistTracklist(source, sourceId);
            });
        });

        container.querySelectorAll('[data-manual-unavailable-open]').forEach(button => {
            button.addEventListener('click', () => {
                window.location.href = '/Tracklist?id=manual-unavailable&type=playlist&source=manual-unavailable';
            });
        });

        const closePlaylistActionMenus = () => {
            container.querySelectorAll('[data-playlist-menu]').forEach(menu => {
                menu.hidden = true;
            });
            container.querySelectorAll('[data-playlist-menu-toggle]').forEach(toggle => {
                toggle.setAttribute('aria-expanded', 'false');
            });
        };

        container.querySelectorAll('[data-playlist-menu-toggle]').forEach(button => {
            button.addEventListener('click', (event) => {
                event.stopPropagation();
                const source = button.dataset.playlistMenuToggle;
                const sourceId = button.dataset.playlistId;
                const menu = source && sourceId
                    ? container.querySelector(`[data-playlist-menu="${escapeSelectorValue(source)}"][data-playlist-id="${escapeSelectorValue(sourceId)}"]`)
                    : null;
                const shouldOpen = Boolean(menu?.hidden);
                closePlaylistActionMenus();
                if (menu && shouldOpen) {
                    menu.hidden = false;
                    button.setAttribute('aria-expanded', 'true');
                }
            });
        });

        if (container.dataset.playlistMenuBound !== 'true') {
            document.addEventListener('click', () => {
                closePlaylistActionMenus();
            });
            container.dataset.playlistMenuBound = 'true';
        }

        container.querySelectorAll('[data-playlist-action="remove"]').forEach(button => {
            button.addEventListener('click', async () => {
                const source = button.dataset.playlistSource;
                const sourceId = button.dataset.playlistId;
                if (!source || !sourceId) return;
                const playlistName = button.dataset.playlistName || 'this playlist';
                const confirmed = await confirmWithAppUi(
                    `Stop monitoring ${playlistName}? Existing downloads are kept.`,
                    { title: 'Unmonitor Playlist', okText: 'Unmonitor' });
                if (!confirmed) {
                    return;
                }
                const card = button.closest('.watchlist-playlist-card-v2');
                const previousOpacity = card ? card.style.opacity : '';
                button.disabled = true;
                if (card) {
                    card.style.opacity = '0.45';
                }
                try {
                    await fetchJson(`/api/library/playlists/${encodeURIComponent(source)}/${encodeURIComponent(sourceId)}`, { method: 'DELETE' });
                    if (monitoredPlaylistPreferenceKeys) {
                        monitoredPlaylistPreferenceKeys.delete(`${source}:${sourceId}`);
                        pruneStoredPlaylistPreferences(monitoredPlaylistPreferenceKeys);
                    }
                    if (card) {
                        card.remove();
                    }
                    const remainingItems = refreshPlaylistWatchlistAfterRemoval(container);
                    if (remainingItems.length === 0) {
                        container.innerHTML = '<div class="watchlist-empty-state">No monitored playlists yet.</div>';
                    }
                    if (mergeButton) {
                        mergeButton.disabled = remainingItems.length < 2;
                    }
                    await refreshAfterSuccessfulAction(() => loadPlaylistBlockedRules(), 'blocked rules');
                } catch (error) {
                    button.disabled = false;
                    if (card) {
                        card.style.opacity = previousOpacity;
                    }
                    showToast(`Playlist remove failed: ${error.message}`, true);
                }
            });
        });

        container.querySelectorAll('[data-playlist-action="sync"]').forEach(button => {
            button.addEventListener('click', () => runButtonAction(button, async () => {
                const source = button.dataset.playlistSource;
                const sourceId = button.dataset.playlistId;
                if (!source || !sourceId) return;
                try {
                    const result = await fetchJson(`/api/library/playlists/${encodeURIComponent(source)}/${encodeURIComponent(sourceId)}/sync`, { method: 'POST' });
                    showToast(result?.message || 'Playlist sync scheduled.');
                } catch (error) {
                    showToast(`Playlist sync failed: ${error.message}`, true);
                }
            }));
        });

        const bindPlaylistRuntimeAction = ({
            action,
            confirmMessage,
            confirmTitle,
            okText,
            endpointSuffix,
            successMessage,
            failurePrefix,
            resolveSuccessMessage
        }) => {
            container.querySelectorAll(`[data-playlist-action="${action}"]`).forEach(button => {
                button.addEventListener('click', async (event) => {
                    event.preventDefault();
                    event.stopPropagation();
                    const source = button.dataset.playlistSource;
                    const sourceId = button.dataset.playlistId;
                    if (!source || !sourceId) return;
                    try {
                        const confirmed = await confirmWithAppUi(
                            confirmMessage,
                            { title: confirmTitle, okText });
                        if (!confirmed) {
                            return;
                        }
                        button.disabled = true;
                        try {
                            const result = await fetchJson(`/api/library/playlists/${encodeURIComponent(source)}/${encodeURIComponent(sourceId)}/${endpointSuffix}`, { method: 'POST' });
                            showToast(resolveSuccessMessage ? resolveSuccessMessage(result) : successMessage);
                        } catch (error) {
                            showToast(`${failurePrefix}: ${error.message}`, true);
                            button.disabled = false;
                            return;
                        }
                        await refreshAfterSuccessfulAction(() => loadPlaylistWatchlist(), 'playlist watchlist');
                        button.disabled = false;
                    } catch (error) {
                        showToast(`Failed to open confirmation dialog: ${error?.message || 'Unknown error'}`, true);
                    }
                });
            });
        };

        bindPlaylistRuntimeAction({
            action: 'reset-runtime',
            confirmMessage: 'Reset runtime state for this playlist and trigger a fresh attempt?',
            confirmTitle: 'Reset Playlist Runtime',
            okText: 'Reset Runtime',
            endpointSuffix: 'reset-runtime',
            successMessage: 'Playlist runtime reset.',
            failurePrefix: 'Playlist runtime reset failed'
        });

        bindPlaylistRuntimeAction({
            action: 'reset-skip',
            confirmMessage: 'Reset this playlist and move scheduler focus to the next playlist?',
            confirmTitle: 'Reset and Skip',
            okText: 'Reset and Skip',
            endpointSuffix: 'reset-and-skip',
            failurePrefix: 'Reset and skip failed',
            resolveSuccessMessage: result => {
                if (result?.skipped && result?.nextSource && result?.nextSourceId) {
                    return `Reset done. Active moved to ${result.nextSource}:${result.nextSourceId}.`;
                }
                return 'Playlist reset done.';
            }
        });

        container.querySelectorAll('[data-playlist-action="refresh-artwork"]').forEach(button => {
            button.addEventListener('click', () => runButtonAction(button, async () => {
                const source = button.dataset.playlistSource;
                const sourceId = button.dataset.playlistId;
                if (!source || !sourceId) return;
                try {
                    await fetchJson(`/api/library/playlists/${encodeURIComponent(source)}/${encodeURIComponent(sourceId)}/refresh-artwork`, { method: 'POST' });
                } catch (error) {
                    showToast(`Artwork refresh failed: ${error.message}`, true);
                    return;
                }
                // The artwork is already refreshed on the server; a failed reload is a
                // separate problem and must not be reported as a failed refresh.
                showToast('Playlist artwork refreshed.');
                await refreshAfterSuccessfulAction(() => loadPlaylistWatchlist(), 'playlist watchlist');
                await refreshAfterSuccessfulAction(() => loadPlaylistBlockedRules(), 'blocked rules');
            }));
        });

        container.querySelectorAll('[data-playlist-action="choose-artwork"]').forEach(button => {
            button.addEventListener('click', async () => {
                const source = button.dataset.playlistSource;
                const sourceId = button.dataset.playlistId;
                const playlistName = button.dataset.playlistName || 'Playlist';
                if (!source || !sourceId) return;
                const opened = await openSharedPlaylistArtworkPickerViaShared(source, sourceId, playlistName);
                if (opened) {
                    await refreshAfterSuccessfulAction(() => loadPlaylistWatchlist(), 'playlist watchlist');
                    await refreshAfterSuccessfulAction(() => loadPlaylistBlockedRules(), 'blocked rules');
                }
            });
        });

        container.querySelectorAll('[data-playlist-action="settings"]').forEach(button => {
            button.addEventListener('click', async () => {
                const source = button.dataset.playlistSource;
                const sourceId = button.dataset.playlistId;
                const playlistName = button.dataset.playlistName || 'Playlist';
                if (!source || !sourceId) return;
                button.disabled = true;
                try {
                    await openPlaylistSettingsPanel(source, sourceId, playlistName, playlistPrefsPromise);
                } catch (error) {
                    showToast(`Playlist settings failed to load: ${error?.message || 'Unknown error'}`, true);
                } finally {
                    button.disabled = false;
                }
            });
        });

        playlistPrefsPromise.then((playlistPrefs) => {
            tryOpenPendingPlaylistSettings(playlistPrefs);
        }).catch(() => {
            // Ignore preference hydration failures here; settings panel handles missing prefs.
        });
        container.dataset.stale = 'false';
        container.dataset.loadState = 'ready';
    } catch (error) {
        if (signal.aborted) return;
        container.dataset.loadState = 'error';
        container.innerHTML = `<div class="watchlist-empty-state">Failed to load playlists: ${escapeHtml(error?.message || 'Unknown error')}</div>`;
    }
}

globalThis.loadPlaylistWatchlist = loadPlaylistWatchlist;

function renderManualUnavailablePlaylistCard(count, imageUrl) {
    const normalizedCount = Math.max(0, Number(count) || 0);
    if (normalizedCount <= 0) {
        return '';
    }

    const safeImageUrl = toSafeHttpUrl(imageUrl || '/images/unavailable/unavailable.jpg') || '/images/unavailable/unavailable.jpg';
    const trackLabel = `${normalizedCount} unavailable track${normalizedCount === 1 ? '' : 's'}`;
    return `<div class="watchlist-playlist-card-v2 watchlist-playlist-card-v2--manual-unavailable" data-manual-unavailable-card="true">
        <button class="watchlist-card-art" type="button" data-manual-unavailable-open="true">
            <img src="${escapeHtml(safeImageUrl)}" alt="Unavailable Tracks" loading="lazy" decoding="async" />
            <div class="playlist-watchlist-presentation-slot">
                <span class="playlist-watchlist-state-badge playlist-watchlist-state-badge--unavailable" title="${escapeHtml(trackLabel)}"><i class="fa-solid fa-triangle-exclamation"></i></span>
            </div>
        </button>
        <div class="watchlist-card-strip">
            <div class="watchlist-card-name">Unavailable Tracks</div>
            <div class="watchlist-card-meta">${escapeHtml(trackLabel)}</div>
            <div class="watchlist-card-meta">Manual downloads only</div>
        </div>
    </div>`;
}

function bindPlaylistWatchlistTabHydration() {
    const watchlistTab = document.getElementById('watchlist-tab');
    const playlistSubTab = document.getElementById('watchlist-playlists-tab');
    const playlistPane = document.getElementById('watchlist-playlists-content');
    const artistSubTab = document.getElementById('watchlist-artists-tab');
    const artistPane = document.getElementById('watchlist-artists-content');
    const blockedSubTab = document.getElementById('watchlist-blocked-tab');
    const blockedPane = document.getElementById('watchlist-blocked-content');
    if (!playlistPane || playlistPane.dataset.playlistHydrationBound === 'true') {
        return;
    }

    const isWatchlistParentActive = () => {
        const watchlistPane = document.getElementById('watchlist-content');
        return watchlistPane
            ? watchlistPane.classList.contains('active') || watchlistPane.classList.contains('show')
            : watchlistTab?.classList.contains('active') === true;
    };
    const isPaneActive = (pane) => pane
        && (pane.classList.contains('active') || pane.classList.contains('show'));
    const shouldLoadContainer = (container) => {
        if (!container || container.dataset.loadState === 'loading') {
            return false;
        }

        const hasRenderableContent = container.childElementCount > 0 || container.textContent.trim().length > 0;
        return container.dataset.loadState !== 'ready'
            || container.dataset.stale === 'true'
            || !hasRenderableContent;
    };
    const ensurePlaylistWatchlistLoaded = () => {
        if (!isWatchlistParentActive() || !isPaneActive(playlistPane)) {
            return;
        }

        const container = document.getElementById('playlistWatchlistContainer');
        if (!shouldLoadContainer(container)) {
            return;
        }

        container.dataset.stale = 'false';
        void loadPlaylistWatchlist();
    };
    const ensureBlockedWatchlistLoaded = () => {
        if (!isWatchlistParentActive() || !isPaneActive(blockedPane)) {
            return;
        }

        const container = document.getElementById('blockedWatchlistContainer');
        if (!shouldLoadContainer(container)) {
            return;
        }

        container.dataset.stale = 'false';
        void loadPlaylistBlockedRules();
    };
    const ensureArtistWatchlistLoaded = () => {
        if (!isWatchlistParentActive() || !isPaneActive(artistPane)) {
            return;
        }

        const container = document.getElementById('watchlistContainer');
        if (!shouldLoadContainer(container)) {
            return;
        }

        container.dataset.stale = 'false';
        void loadWatchlist();
    };

    const ensureActiveWatchlistSubTabLoaded = () => {
        ensurePlaylistWatchlistLoaded();
        ensureBlockedWatchlistLoaded();
        ensureArtistWatchlistLoaded();
    };

    watchlistTab?.addEventListener('shown.bs.tab', ensureActiveWatchlistSubTabLoaded);
    playlistSubTab?.addEventListener('shown.bs.tab', ensurePlaylistWatchlistLoaded);
    artistSubTab?.addEventListener('shown.bs.tab', ensureArtistWatchlistLoaded);
    blockedSubTab?.addEventListener('shown.bs.tab', ensureBlockedWatchlistLoaded);

    // The runtime poll belongs to the Watchlist tab. Leaving the parent tab or the playlist
    // sub-tab must stop the 10s interval instead of polling a pane nobody can see.
    [watchlistTab, playlistSubTab, artistSubTab, blockedSubTab].forEach(tab => {
        tab?.addEventListener('hidden.bs.tab', () => syncPlaylistWatchlistRuntimeRefreshState());
        tab?.addEventListener('shown.bs.tab', () => syncPlaylistWatchlistRuntimeRefreshState());
    });

    bindPlaylistWatchlistFilters();
    bindBlockedWatchlistFilters();
    ensureActiveWatchlistSubTabLoaded();

    playlistPane.dataset.playlistHydrationBound = 'true';
    if (blockedPane) {
        blockedPane.dataset.blockedHydrationBound = 'true';
    }
}

document.addEventListener('DOMContentLoaded', () => {
    bindPlaylistWatchlistRealtimeRefresh();
    bindPlaylistWatchlistTabHydration();
});

function tryOpenPendingPlaylistSettings(playlistPrefs) {
    try {
        const pendingSettings = sessionStorage.getItem('playlist-watchlist-open-settings');
        if (!pendingSettings) {
            return;
        }

        sessionStorage.removeItem('playlist-watchlist-open-settings');
        const parsed = JSON.parse(pendingSettings);
        const pendingSource = String(parsed?.source || '').trim();
        const pendingSourceId = String(parsed?.sourceId || '').trim();
        const pendingName = String(parsed?.name || 'Playlist').trim() || 'Playlist';
        if (!pendingSource || !pendingSourceId) {
            return;
        }

        setTimeout(() => {
            openPlaylistSettingsPanel(pendingSource, pendingSourceId, pendingName, playlistPrefs)
                .catch(error => showToast(`Playlist settings failed to load: ${error?.message || 'Unknown error'}`, true));
        }, 0);
    } catch {
    }
}

function buildMergeSourceSection(items) {
    const sourceSection = document.createElement('div');
    sourceSection.className = 'playlist-settings-section';
    sourceSection.innerHTML = '<div class="playlist-settings-section-title">Playlists to merge</div>';
    const sourceList = document.createElement('div');
    sourceList.className = 'routing-rules-list merge-source-list';
    items.forEach((item, index) => {
        const row = document.createElement('label');
        row.className = 'merge-source-row';
        const checkbox = document.createElement('input');
        checkbox.type = 'checkbox';
        checkbox.className = 'form-check-input';
        checkbox.dataset.mergeSource = item.source || '';
        checkbox.dataset.mergeSourceId = item.sourceId || '';
        checkbox.checked = index < 2;
        const sourceLabelWrap = document.createElement('div');
        sourceLabelWrap.className = 'merge-source-label-wrap';
        const sourceName = document.createElement('div');
        sourceName.className = 'merge-source-name';
        sourceName.textContent = item.name || 'Playlist';
        const sourceMeta = document.createElement('div');
        sourceMeta.className = 'merge-source-meta';
        sourceMeta.textContent = String(item.source || '').toUpperCase();
        sourceLabelWrap.appendChild(sourceName);
        sourceLabelWrap.appendChild(sourceMeta);
        row.appendChild(checkbox);
        row.appendChild(sourceLabelWrap);
        sourceList.appendChild(row);
    });
    sourceSection.appendChild(sourceList);
    return { sourceSection, sourceList };
}

function buildMergeTextSection(title, element, hintText) {
    const section = document.createElement('div');
    section.className = 'playlist-settings-section';
    section.innerHTML = `<div class="playlist-settings-section-title">${title}</div>`;
    section.appendChild(element);
    if (hintText) {
        const hint = document.createElement('div');
        hint.className = 'playlist-settings-section-label';
        hint.textContent = hintText;
        section.appendChild(hint);
    }
    return section;
}

function buildMergeArtworkSection(items) {
    const section = document.createElement('div');
    section.className = 'playlist-settings-section merge-artwork-section';
    section.innerHTML = '<div class="playlist-settings-section-title">Merged playlist artwork</div>';

    const state = {
        selectedMode: 'source',
        selectedKey: '',
        uploadDataUrl: null,
        uploadFileName: '',
        options: new Map(),
        optionInputs: [],
        uploadInput: null
    };

    const sourceGrid = document.createElement('div');
    sourceGrid.className = 'merge-artwork-grid';

    items.forEach(item => {
        const imageUrl = toSafeHttpUrl(item?.imageUrl || '');
        if (!isManagedPlaylistVisualUrl(imageUrl)) {
            return;
        }

        const key = buildMergeArtworkKey(item);
        if (!key || state.options.has(key)) {
            return;
        }

        const option = {
            key,
            source: String(item.source || '').trim(),
            sourceId: String(item.sourceId || '').trim(),
            imageUrl,
            name: String(item.name || 'Playlist').trim()
        };
        state.options.set(key, option);

        const label = document.createElement('label');
        label.className = 'merge-artwork-option';
        label.dataset.mergeArtworkKey = key;

        const radio = document.createElement('input');
        radio.type = 'radio';
        radio.name = 'mergeArtworkChoice';
        radio.className = 'form-check-input';
        radio.value = key;
        radio.addEventListener('change', () => {
            if (radio.checked) {
                state.selectedMode = 'source';
                state.selectedKey = key;
            }
        });

        const image = document.createElement('img');
        image.src = imageUrl;
        image.alt = option.name;
        image.loading = 'lazy';
        image.decoding = 'async';

        const caption = document.createElement('span');
        caption.textContent = option.name;

        label.appendChild(radio);
        label.appendChild(image);
        label.appendChild(caption);
        sourceGrid.appendChild(label);
        state.optionInputs.push(radio);

        if (!state.selectedKey) {
            state.selectedKey = key;
            radio.checked = true;
        }
    });

    if (state.options.size > 0) {
        section.appendChild(sourceGrid);
    }

    const uploadWrap = document.createElement('div');
    uploadWrap.className = 'merge-artwork-upload';

    const uploadLabel = document.createElement('label');
    uploadLabel.className = 'merge-target-row';
    const uploadRadio = document.createElement('input');
    uploadRadio.type = 'radio';
    uploadRadio.name = 'mergeArtworkChoice';
    uploadRadio.className = 'form-check-input';
    uploadRadio.addEventListener('change', () => {
        if (uploadRadio.checked) {
            state.selectedMode = 'upload';
        }
    });
    const uploadText = document.createElement('div');
    uploadText.className = 'merge-target-label';
    uploadText.textContent = 'Use custom artwork from this device';
    uploadLabel.appendChild(uploadRadio);
    uploadLabel.appendChild(uploadText);

    const fileInput = document.createElement('input');
    fileInput.type = 'file';
    fileInput.accept = 'image/jpeg,image/png,image/webp,image/gif';
    fileInput.className = 'form-control';
    state.uploadInput = fileInput;

    const preview = document.createElement('div');
    preview.className = 'merge-artwork-upload-preview';
    preview.textContent = 'No custom artwork selected.';

    fileInput.addEventListener('change', () => {
        const file = fileInput.files && fileInput.files[0] ? fileInput.files[0] : null;
        if (!file) {
            state.uploadDataUrl = null;
            state.uploadFileName = '';
            preview.textContent = 'No custom artwork selected.';
            return;
        }

        if (!file.type || !file.type.startsWith('image/')) {
            showToast('Select a valid image file for merged playlist artwork.', true);
            fileInput.value = '';
            return;
        }

        if (file.size > 8 * 1024 * 1024) {
            showToast('Merged playlist artwork must be 8 MB or smaller.', true);
            fileInput.value = '';
            return;
        }

        const reader = new FileReader();
        reader.onload = () => {
            state.uploadDataUrl = typeof reader.result === 'string' ? reader.result : null;
            state.uploadFileName = file.name || '';
            state.selectedMode = 'upload';
            uploadRadio.checked = true;
            preview.innerHTML = state.uploadDataUrl
                ? `<img src="${escapeHtml(state.uploadDataUrl)}" alt="${escapeHtml(state.uploadFileName || 'Custom artwork')}"><span>${escapeHtml(state.uploadFileName || 'Custom artwork')}</span>`
                : 'No custom artwork selected.';
        };
        reader.onerror = () => {
            state.uploadDataUrl = null;
            state.uploadFileName = '';
            showToast('Failed to read selected artwork file.', true);
        };
        reader.readAsDataURL(file);
    });

    uploadWrap.appendChild(uploadLabel);
    uploadWrap.appendChild(fileInput);
    uploadWrap.appendChild(preview);
    section.appendChild(uploadWrap);

    if (state.options.size === 0) {
        state.selectedMode = 'upload';
        uploadRadio.checked = true;
    }

    return { artworkSection: section, artworkState: state };
}

function buildMergeArtworkKey(item) {
    const source = String(item?.source || '').trim();
    const sourceId = String(item?.sourceId || '').trim();
    return source && sourceId ? `${source}:${sourceId}` : '';
}

function isManagedPlaylistVisualUrl(value) {
    const url = String(value || '').trim().toLowerCase();
    try {
        const parsed = new URL(url, globalThis.location.origin);
        return parsed.origin === globalThis.location.origin
            && /^\/api\/library\/playlists\/[^/]+\/[^/]+\/visual$/.test(parsed.pathname);
    } catch { return false; }
}

function syncMergeArtworkAvailability(sourceList, artworkState) {
    if (!artworkState || !sourceList) {
        return;
    }

    const selectedKeys = new Set(Array.from(sourceList.querySelectorAll('input[type="checkbox"]:checked'))
        .map(input => `${String(input.dataset.mergeSource || '').trim()}:${String(input.dataset.mergeSourceId || '').trim()}`));
    let firstEnabledInput = null;
    artworkState.optionInputs.forEach(input => {
        const enabled = selectedKeys.has(input.value);
        input.disabled = !enabled;
        input.closest('.merge-artwork-option')?.classList.toggle('is-disabled', !enabled);
        if (enabled && !firstEnabledInput) {
            firstEnabledInput = input;
        }
    });

    if (artworkState.selectedMode === 'source' && !selectedKeys.has(artworkState.selectedKey)) {
        if (firstEnabledInput) {
            firstEnabledInput.checked = true;
            artworkState.selectedKey = firstEnabledInput.value;
        } else {
            artworkState.selectedKey = '';
            artworkState.selectedMode = 'upload';
            if (artworkState.uploadInput) {
                const uploadRadio = artworkState.uploadInput
                    .closest('.merge-artwork-upload')
                    ?.querySelector('input[type="radio"]');
                if (uploadRadio) {
                    uploadRadio.checked = true;
                }
            }
        }
    }
}

/// <summary>
/// The servers that can actually receive a merge right now. A server that is not connected is
/// never offered, because the sync writers reject it and the merge would fail or half-succeed.
/// </summary>
async function loadMergeTargetServers() {
    try {
        const targets = await fetchJson('/api/library/playlists/merge-target-servers');
        if (!Array.isArray(targets)) {
            return [];
        }

        return targets
            .map(target => ({
                value: String(target?.value || '').trim().toLowerCase(),
                label: String(target?.label || '').trim() || target?.value || ''
            }))
            .filter(target => target.value && target.label);
    } catch {
        return [];
    }
}

/// <summary>
/// Stand-in for a server that is not connected, so the payload and validation keep the same
/// three booleans without ever offering the option.
/// </summary>
function createDisabledMergeTargetCheckbox() {
    const checkbox = document.createElement('input');
    checkbox.type = 'checkbox';
    checkbox.checked = false;
    checkbox.disabled = true;
    checkbox.className = 'form-check-input';
    return checkbox;
}

function buildMergeTargetRow(label, checked) {
    const row = document.createElement('label');
    row.className = 'merge-target-row';
    const checkbox = document.createElement('input');
    checkbox.type = 'checkbox';
    checkbox.className = 'form-check-input';
    checkbox.checked = checked;
    const text = document.createElement('div');
    text.className = 'merge-target-label';
    text.textContent = label;
    row.appendChild(checkbox);
    row.appendChild(text);
    return { row, checkbox };
}

function createMergeTargetPlaylistLoader() {
    const cache = new Map();
    return async function loadTargetPlaylistOptions(target, selectElement) {
        const normalizedTarget = String(target || '').trim().toLowerCase();
        if (!normalizedTarget) {
            return;
        }

        if (!cache.has(normalizedTarget)) {
            const items = await fetchJson(`/api/library/playlists/merge-target-playlists?target=${encodeURIComponent(normalizedTarget)}`);
            cache.set(normalizedTarget, Array.isArray(items) ? items : []);
        }

        const options = cache.get(normalizedTarget) || [];
        const defaultLabel = `Select existing ${
            normalizedTarget === 'plex'
                ? 'Plex'
                : normalizedTarget === 'jellyfin'
                    ? 'Jellyfin'
                    : 'Navidrome'
        } playlist`;
        selectElement.innerHTML = `<option value="">${defaultLabel}</option>`;
        options.forEach(item => appendMergeTargetPlaylistOption(selectElement, item));
    };
}

function appendMergeTargetPlaylistOption(selectElement, item) {
    const option = document.createElement('option');
    option.value = String(item.id || '').trim();
    if (!option.value) {
        return;
    }

    const count = Number.isFinite(Number(item.trackCount)) ? ` (${Number(item.trackCount)} tracks)` : '';
    option.textContent = `${String(item.name || option.value)}${count}`;
    selectElement.appendChild(option);
}

async function refreshExistingTargetPlaylistControls(controls, loadTargetPlaylistOptions) {
    const useExisting = controls.useExistingCheck.checked;
    const allowPlex = useExisting && controls.plexCheck.checked;
    const allowJellyfin = useExisting && controls.jellyfinCheck.checked;
    const allowNavidrome = useExisting && controls.navidromeCheck.checked;

    controls.plexExistingSelect.hidden = !allowPlex;
    controls.jellyfinExistingSelect.hidden = !allowJellyfin;
    controls.navidromeExistingSelect.hidden = !allowNavidrome;
    controls.plexExistingSelect.disabled = !allowPlex;
    controls.jellyfinExistingSelect.disabled = !allowJellyfin;
    controls.navidromeExistingSelect.disabled = !allowNavidrome;

    // One target failing must not leave the other two selects unrefreshed.
    const results = await Promise.allSettled([
        refreshMergeTargetSelect('plex', allowPlex, controls.plexExistingSelect, loadTargetPlaylistOptions),
        refreshMergeTargetSelect('jellyfin', allowJellyfin, controls.jellyfinExistingSelect, loadTargetPlaylistOptions),
        refreshMergeTargetSelect('navidrome', allowNavidrome, controls.navidromeExistingSelect, loadTargetPlaylistOptions)
    ]);
    const failure = results.find(result => result.status === 'rejected');
    if (failure) {
        throw failure.reason;
    }
}

async function refreshMergeTargetSelect(target, enabled, selectElement, loadTargetPlaylistOptions) {
    if (!enabled) {
        selectElement.value = '';
        return;
    }

    // Reloading the option list must not discard the playlist already chosen here; a toggle
    // on a different target used to clear this one back to the default option.
    const previousValue = String(selectElement.value || '');
    await loadTargetPlaylistOptions(target, selectElement);
    if (!previousValue) {
        return;
    }

    const options = Array.from(selectElement.options || []);
    if (options.some(option => String(option.value) === previousValue)) {
        selectElement.value = previousValue;
    }
}

function bindMergeTargetToggle(checkbox, refresh) {
    checkbox.addEventListener('change', () => {
        Promise.resolve()
            .then(refresh)
            .catch(error => {
                showToast(`Failed to load target playlists: ${error?.message || 'Unknown error'}`, true);
            });
    });
}

function collectSelectedMergePlaylists(sourceList) {
    return Array.from(sourceList.querySelectorAll('input[type="checkbox"]:checked'))
        .map(input => ({
            source: String(input.dataset.mergeSource || '').trim(),
            sourceId: String(input.dataset.mergeSourceId || '').trim()
        }))
        .filter(item => item.source && item.sourceId);
}

function validateMergeSelection(selectedPlaylists, controls, artworkState) {
    if (selectedPlaylists.length < 2) {
        showToast('Select at least two monitored playlists to merge.', true);
        return false;
    }

    const availableTargets = ['plex', 'jellyfin', 'navidrome']
        .filter(target => controls[`${target}Check`] && !controls[`${target}Check`].disabled);
    if (availableTargets.length === 0) {
        showToast('No media server is connected. Connect Plex, Jellyfin or Navidrome in Login first.', true);
        return false;
    }

    if (!controls.plexCheck.checked && !controls.jellyfinCheck.checked && !controls.navidromeCheck.checked) {
        showToast('Select at least one merge target.', true);
        return false;
    }

    if (artworkState?.selectedMode === 'upload' && !artworkState.uploadDataUrl) {
        showToast('Select a custom artwork image or choose one of the playlist covers.', true);
        return false;
    }

    if (!controls.useExistingCheck.checked) {
        return true;
    }

    if (controls.plexCheck.checked && !controls.plexExistingSelect.value) {
        showToast('Select an existing Plex playlist.', true);
        return false;
    }

    if (controls.jellyfinCheck.checked && !controls.jellyfinExistingSelect.value) {
        showToast('Select an existing Jellyfin playlist.', true);
        return false;
    }

    if (controls.navidromeCheck.checked && !controls.navidromeExistingSelect.value) {
        showToast('Select an existing Navidrome playlist.', true);
        return false;
    }

    return true;
}

function buildMergePayload(selectedPlaylists, inputs, controls, artworkState) {
    const selectedArtwork = artworkState?.selectedMode === 'source'
        ? artworkState.options.get(artworkState.selectedKey)
        : null;
    return {
        playlists: selectedPlaylists,
        name: String(inputs.nameInput.value || '').trim(),
        description: String(inputs.descriptionInput.value || '').trim(),
        artworkDataUrl: artworkState?.selectedMode === 'upload' ? artworkState.uploadDataUrl : null,
        artworkSource: selectedArtwork ? selectedArtwork.source : null,
        artworkSourceId: selectedArtwork ? selectedArtwork.sourceId : null,
        syncMode: inputs.syncModeSelect.value || 'mirror',
        syncToPlex: controls.plexCheck.checked,
        syncToJellyfin: controls.jellyfinCheck.checked,
        syncToNavidrome: controls.navidromeCheck.checked,
        existingPlexPlaylistId: controls.useExistingCheck.checked && controls.plexCheck.checked
            ? String(controls.plexExistingSelect.value || '').trim()
            : null,
        existingJellyfinPlaylistId: controls.useExistingCheck.checked && controls.jellyfinCheck.checked
            ? String(controls.jellyfinExistingSelect.value || '').trim()
            : null,
        existingNavidromePlaylistId: controls.useExistingCheck.checked && controls.navidromeCheck.checked
            ? String(controls.navidromeExistingSelect.value || '').trim()
            : null
    };
}

async function openPlaylistMergePanel(items) {
    if (!Array.isArray(items) || items.length < 2) {
        showToast('Add at least two monitored playlists before merging.', true);
        return;
    }

    if (!globalThis.DeezSpoTag?.ui?.showModal) {
        showToast('Merge panel unavailable.', true);
        return;
    }

    const panel = document.createElement('div');
    panel.className = 'playlist-settings-panel watchlist-playlist-settings';

    const { sourceSection, sourceList } = buildMergeSourceSection(items);
    panel.appendChild(sourceSection);

    const { artworkSection, artworkState } = buildMergeArtworkSection(items);
    panel.appendChild(artworkSection);
    sourceList.addEventListener('change', () => syncMergeArtworkAvailability(sourceList, artworkState));
    syncMergeArtworkAvailability(sourceList, artworkState);

    const nameInput = document.createElement('input');
    nameInput.className = 'form-control';
    nameInput.type = 'text';
    nameInput.maxLength = 200;
    nameInput.value = 'Merged Monitored Playlist';
    panel.appendChild(buildMergeTextSection('Merged playlist name', nameInput));

    const descriptionInput = document.createElement('textarea');
    descriptionInput.className = 'form-control';
    descriptionInput.rows = 3;
    descriptionInput.placeholder = 'Write a custom description for the merged playlist.';
    panel.appendChild(buildMergeTextSection(
        'Description',
        descriptionInput,
        'Source attribution will include your DeezSpoTag username.'));

    // Only servers that are actually connected are offered. Offering an unconfigured one made
    // the merge fail or only partially succeed with no clear explanation.
    const targetSection = document.createElement('div');
    targetSection.className = 'playlist-settings-section';
    targetSection.innerHTML = '<div class="playlist-settings-section-title">Sync targets</div>';
    const targetList = document.createElement('div');
    targetList.className = 'routing-rules-list merge-target-list';
    const targetStatus = document.createElement('div');
    targetStatus.className = 'playlist-settings-section-label';
    targetStatus.textContent = 'Checking connected servers…';
    targetSection.appendChild(targetStatus);
    targetSection.appendChild(targetList);
    panel.appendChild(targetSection);

    const configuredTargets = await loadMergeTargetServers();
    targetStatus.remove();
    const mergeTargetControls = {};
    if (configuredTargets.length === 0) {
        const empty = document.createElement('div');
        empty.className = 'playlist-settings-section-label';
        empty.textContent = 'No media server is connected. Connect Plex, Jellyfin or Navidrome in Login to sync a merged playlist.';
        targetSection.appendChild(empty);
    } else {
        configuredTargets.forEach((target, index) => {
            const { row, checkbox } = buildMergeTargetRow(target.label, index === 0);
            row.dataset.mergeTarget = target.value;
            targetList.appendChild(row);
            mergeTargetControls[target.value] = checkbox;
        });
    }

    const plexCheck = mergeTargetControls.plex || createDisabledMergeTargetCheckbox();
    const jellyfinCheck = mergeTargetControls.jellyfin || createDisabledMergeTargetCheckbox();
    const navidromeCheck = mergeTargetControls.navidrome || createDisabledMergeTargetCheckbox();

    const existingTargetSection = document.createElement('div');
    existingTargetSection.className = 'playlist-settings-section';
    existingTargetSection.innerHTML = '<div class="playlist-settings-section-title">Target playlist option</div>';
    const useExistingWrap = document.createElement('label');
    useExistingWrap.className = 'merge-target-row';
    const useExistingCheck = document.createElement('input');
    useExistingCheck.type = 'checkbox';
    useExistingCheck.className = 'form-check-input';
    const useExistingText = document.createElement('div');
    useExistingText.className = 'merge-target-label';
    useExistingText.textContent = 'Merge into existing playlist on target server';
    useExistingWrap.appendChild(useExistingCheck);
    useExistingWrap.appendChild(useExistingText);
    existingTargetSection.appendChild(useExistingWrap);

    const plexExistingSelect = document.createElement('select');
    plexExistingSelect.className = 'form-select';
    plexExistingSelect.disabled = true;
    plexExistingSelect.hidden = true;
    plexExistingSelect.innerHTML = '<option value="">Select existing Plex playlist</option>';
    existingTargetSection.appendChild(plexExistingSelect);

    const jellyfinExistingSelect = document.createElement('select');
    jellyfinExistingSelect.className = 'form-select';
    jellyfinExistingSelect.disabled = true;
    jellyfinExistingSelect.hidden = true;
    jellyfinExistingSelect.innerHTML = '<option value="">Select existing Jellyfin playlist</option>';
    existingTargetSection.appendChild(jellyfinExistingSelect);

    const navidromeExistingSelect = document.createElement('select');
    navidromeExistingSelect.className = 'form-select';
    navidromeExistingSelect.disabled = true;
    navidromeExistingSelect.hidden = true;
    navidromeExistingSelect.innerHTML = '<option value="">Select existing Navidrome playlist</option>';
    existingTargetSection.appendChild(navidromeExistingSelect);

    panel.appendChild(existingTargetSection);

    const syncModeSection = document.createElement('div');
    syncModeSection.className = 'playlist-settings-section';
    syncModeSection.innerHTML = '<div class="playlist-settings-section-title">Sync behavior</div>';
    const syncModeSelect = document.createElement('select');
    syncModeSelect.className = 'form-select';
    [
        { value: 'mirror', label: 'Mirror source playlist (replace tracks)' },
        { value: 'append', label: 'Append new tracks only (keep existing)' }
    ].forEach(({ value, label }) => {
        const option = document.createElement('option');
        option.value = value;
        option.textContent = label;
        syncModeSelect.appendChild(option);
    });
    syncModeSection.appendChild(syncModeSelect);
    panel.appendChild(syncModeSection);

    const mergeControls = {
        useExistingCheck,
        plexCheck,
        jellyfinCheck,
        navidromeCheck,
        plexExistingSelect,
        jellyfinExistingSelect,
        navidromeExistingSelect
    };
    const loadTargetPlaylistOptions = createMergeTargetPlaylistLoader();

    useExistingCheck.addEventListener('change', async () => {
        try {
            await refreshExistingTargetPlaylistControls(mergeControls, loadTargetPlaylistOptions);
        } catch (error) {
            showToast(`Failed to load target playlists: ${error?.message || 'Unknown error'}`, true);
            useExistingCheck.checked = false;
            try {
                await refreshExistingTargetPlaylistControls(mergeControls, loadTargetPlaylistOptions);
            } catch (retryError) {
                showToast(`Failed to load target playlists: ${retryError?.message || 'Unknown error'}`, true);
            }
        }
    });

    bindMergeTargetToggle(plexCheck, () => refreshExistingTargetPlaylistControls(mergeControls, loadTargetPlaylistOptions));
    bindMergeTargetToggle(jellyfinCheck, () => refreshExistingTargetPlaylistControls(mergeControls, loadTargetPlaylistOptions));
    bindMergeTargetToggle(navidromeCheck, () => refreshExistingTargetPlaylistControls(mergeControls, loadTargetPlaylistOptions));

    const confirmed = await globalThis.DeezSpoTag.ui.showModal({
        title: 'Merge Monitored Playlists',
        message: '',
        allowHtml: false,
        dialogClass: 'is-resizable playlist-settings-modal',
        contentElement: panel,
        buttons: [
            {
                label: 'Merge & Sync',
                value: 'merge',
                primary: true,
                // Validate while the modal is open: returning false keeps the panel (and the
                // target/artwork choices the user just made) on screen.
                onClick: () => validateMergeSelection(
                    collectSelectedMergePlaylists(sourceList),
                    mergeControls,
                    artworkState)
            },
            { label: 'Cancel', value: 'cancel' }
        ]
    });
    if (confirmed?.value !== 'merge') {
        // Dismissing the modal used to return silently, which looked like the merge had run
        // and done nothing.
        showToast('Merge cancelled. No playlist was synced.');
        return;
    }

    const selectedPlaylists = collectSelectedMergePlaylists(sourceList);

    const payload = buildMergePayload(
        selectedPlaylists,
        { nameInput, descriptionInput, syncModeSelect },
        mergeControls,
        artworkState);

    try {
        const result = await fetchJson('/api/library/playlists/merge-sync', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(payload)
        });
        // A partial failure used to read as a total one. Name the servers that failed.
        const failed = (Array.isArray(result?.targets) ? result.targets : [])
            .filter(target => target && target.success !== true);
        if (Array.isArray(result?.targets) && result.targets.length > 0) {
            const summary = result.targets
                .map(target => `${String(target.target || '').toUpperCase()}: ${target.success ? `${target.syncedTracks || 0} synced` : `failed${target.message ? ` (${target.message})` : ''}`}`)
                .join(' | ');
            if (failed.length > 0) {
                showToast(`${result?.message || 'Merge sync partially failed.'} ${summary}`, true);
            } else {
                showToast(`${result?.message || 'Merge sync completed.'} ${summary}`);
            }
        } else {
            showToast(result?.message || 'Merge sync completed.');
        }
    } catch (error) {
        showToast(`Playlist merge failed: ${error?.message || 'Unknown error'}`, true);
    }
}

async function ensurePlaylistSettingsFoldersLoaded() {
    if (!Array.isArray(libraryState.folders) || libraryState.folders.length === 0) {
        try {
            const folders = await fetchJson('/api/library/folders?downloadOnly=true&contentType=music');
            libraryState.folders = Array.isArray(folders)
                ? folders.map(normalizeFolderConversionState)
                : [];
        } catch {
            libraryState.folders = Array.isArray(libraryState.folders) ? libraryState.folders : [];
        }
    }
}

function buildPlaylistTrackCandidateIndexes(trackCandidatesResponse) {
    const trackCandidates = Array.isArray(trackCandidatesResponse) ? trackCandidatesResponse : [];
    const trackCandidateMap = new Map();
    const routingValueIndex = {
        artist: new Map(),
        title: new Map(),
        album: new Map(),
        genre: new Map(),
        year: new Map()
    };
    const explicitModesAvailable = new Set();

    trackCandidates.forEach(candidate => {
        const normalizedCandidate = normalizePlaylistTrackCandidate(candidate);
        if (!normalizedCandidate || trackCandidateMap.has(normalizedCandidate.trackSourceId)) {
            return;
        }

        trackCandidateMap.set(normalizedCandidate.trackSourceId, normalizedCandidate);
        addRoutingValue(routingValueIndex, 'artist', normalizedCandidate.artist);
        addRoutingValue(routingValueIndex, 'title', normalizedCandidate.title);
        addRoutingValue(routingValueIndex, 'album', normalizedCandidate.album);
        if (Number.isInteger(normalizedCandidate.releaseYear)) {
            addRoutingValue(routingValueIndex, 'year', String(normalizedCandidate.releaseYear));
        }
        normalizedCandidate.genres.forEach(genre => addRoutingValue(routingValueIndex, 'genre', genre));

        if (normalizedCandidate.explicit === true) {
            explicitModesAvailable.add('is_true');
        } else if (normalizedCandidate.explicit === false) {
            explicitModesAvailable.add('is_false');
        }
    });

    return { trackCandidateMap, routingValueIndex, explicitModesAvailable };
}

function normalizePlaylistTrackCandidate(candidate) {
    const trackSourceId = String(candidate?.trackSourceId || '').trim();
    if (!trackSourceId) {
        return null;
    }

    const releaseYearRaw = candidate?.releaseYear;
    const releaseYear = Number.isFinite(Number(releaseYearRaw)) ? Number(releaseYearRaw) : null;
    const explicitRaw = candidate?.explicit;
    let explicit = null;
    if (explicitRaw === true) {
        explicit = true;
    } else if (explicitRaw === false) {
        explicit = false;
    }
    const genresRaw = Array.isArray(candidate?.genres) ? candidate.genres : [];

    return {
        trackSourceId,
        isrc: String(candidate?.isrc || '').trim(),
        title: String(candidate?.title || '').trim(),
        artist: String(candidate?.artist || '').trim(),
        album: String(candidate?.album || '').trim(),
        releaseYear,
        explicit,
        genres: genresRaw
            .map(value => String(value || '').trim())
            .filter(Boolean)
    };
}

function addRoutingValue(routingValueIndex, field, rawValue) {
    const value = String(rawValue || '').trim();
    if (!value) {
        return;
    }

    const normalized = value.toLowerCase();
    const bucket = routingValueIndex[field];
    if (bucket && !bucket.has(normalized)) {
        bucket.set(normalized, value);
    }
}

async function openPlaylistSettingsPanel(source, sourceId, playlistName, playlistPrefs) {
    await ensurePlaylistSettingsFoldersLoaded();
    const downloadSourceCatalog = await getWatchlistDownloadSourceCatalog();
    const downloadSourceOptions = [
        { value: '', label: 'Follow global download source' },
        ...downloadSourceCatalog.options
    ];

    const enabledFolders = (libraryState.folders || []).filter(isMusicRecommendationEligibleFolder);

    const prefKey = `${source}:${sourceId}`;
    const serverPrefs = await resolvePlaylistPreferencesForSettings(playlistPrefs, source, sourceId);
    const localPlaylistPrefs = getStoredPreferences('playlistWatchlist');
    const stored = mergePlaylistPreferenceSources(serverPrefs[prefKey], localPlaylistPrefs[prefKey]);

    const trackCandidatesPromise = fetchJson(
        `/api/library/playlists/${encodeURIComponent(source)}/${encodeURIComponent(sourceId)}/tracks`)
        .catch(() => null);
    const [existingRules, existingBlockRules] = await Promise.all([
        fetchJson(`/api/library/playlists/${encodeURIComponent(source)}/${encodeURIComponent(sourceId)}/routing-rules`).catch(() => []),
        fetchJson(`/api/library/playlists/${encodeURIComponent(source)}/${encodeURIComponent(sourceId)}/ignore-rules`).catch(() => [])
    ]);

    const panel = document.createElement('div');
    panel.className = 'playlist-settings-panel watchlist-playlist-settings';

    const panelIntro = document.createElement('div');
    panelIntro.className = 'playlist-settings-intro';
    panelIntro.textContent = 'Tune sync behavior, route matching tracks to folders, and block tracks you do not want synced.';
    panel.appendChild(panelIntro);

    const { routingValueIndex, explicitModesAvailable } =
        buildPlaylistTrackCandidateIndexes([]);

    const routingFieldValues = {
        artist: Array.from(routingValueIndex.artist.values()).sort((a, b) => a.localeCompare(b, undefined, { sensitivity: 'base' })),
        title: Array.from(routingValueIndex.title.values()).sort((a, b) => a.localeCompare(b, undefined, { sensitivity: 'base' })),
        album: Array.from(routingValueIndex.album.values()).sort((a, b) => a.localeCompare(b, undefined, { sensitivity: 'base' })),
        genre: Array.from(routingValueIndex.genre.values()).sort((a, b) => a.localeCompare(b, undefined, { sensitivity: 'base' })),
        year: Array.from(routingValueIndex.year.values()).sort((a, b) => Number(b) - Number(a))
    };

    // Section: Destination folder
    const folderSection = document.createElement('div');
    folderSection.className = 'playlist-settings-section';
    const folderTitle = document.createElement('div');
    folderTitle.className = 'playlist-settings-section-title';
    folderTitle.textContent = 'Destination folder';
    const folderSelect = document.createElement('select');
    folderSelect.className = 'form-select ps-folder-select';
    folderSelect.id = `ps-folder-${source}-${sourceId}`;
    const noFolderOption = document.createElement('option');
    noFolderOption.value = '';
    noFolderOption.textContent = 'No folder';
    folderSelect.appendChild(noFolderOption);
    enabledFolders.forEach((folder) => {
        const option = document.createElement('option');
        option.value = String(folder.id ?? '');
        option.textContent = String(folder.displayName || 'Folder');
        folderSelect.appendChild(option);
    });
    folderSection.appendChild(folderTitle);
    folderSection.appendChild(folderSelect);
    panel.appendChild(folderSection);

    // Section: Atmos destination folder
    const atmosFolderSection = document.createElement('div');
    atmosFolderSection.className = 'playlist-settings-section';
    const atmosFolderTitle = document.createElement('div');
    atmosFolderTitle.className = 'playlist-settings-section-title';
    atmosFolderTitle.textContent = 'Atmos destination folder';
    const atmosFolderSelect = document.createElement('select');
    atmosFolderSelect.className = 'form-select ps-atmos-folder-select';
    atmosFolderSelect.id = `ps-atmos-folder-${source}-${sourceId}`;
    const globalAtmosOption = document.createElement('option');
    globalAtmosOption.value = '';
    globalAtmosOption.textContent = 'Use global Atmos folder';
    atmosFolderSelect.appendChild(globalAtmosOption);
    enabledFolders.forEach((folder) => {
        const option = document.createElement('option');
        option.value = String(folder.id ?? '');
        option.textContent = String(folder.displayName || 'Folder');
        atmosFolderSelect.appendChild(option);
    });
    const atmosFolderHint = document.createElement('div');
    atmosFolderHint.className = 'playlist-settings-help';
    atmosFolderHint.textContent = 'Used when download mode includes Atmos (Dual quality or Atmos only).';
    atmosFolderSection.appendChild(atmosFolderTitle);
    atmosFolderSection.appendChild(atmosFolderSelect);
    atmosFolderSection.appendChild(atmosFolderHint);
    panel.appendChild(atmosFolderSection);

    panel.appendChild(await createPlaylistSyncTargetsSection(source, sourceId, stored.syncTargets));

    const playlistEngine = createPlaylistSettingsSelectSection({
        title: 'Download engine',
        selectClass: 'ps-engine-select',
        selectId: `ps-engine-${source}-${sourceId}`,
        options: downloadSourceOptions,
        value: '',
        helpText: 'Exact-match watchlist mapping pins to Deezer when a Deezer ID/ISRC match is found.'
    });
    const engineSelect = playlistEngine.select;
    panel.appendChild(playlistEngine.section);
    const customEngineOrder = createWatchlistDownloadEngineOrderSection(
        stored.downloadEngineOrder,
        downloadSourceCatalog.defaultDownloadEngineOrder);
    panel.appendChild(customEngineOrder.section);

    const playlistDownloadMode = createPlaylistSettingsSelectSection({
        title: 'Download mode',
        selectClass: 'ps-download-mode-select',
        selectId: `ps-download-mode-${source}-${sourceId}`,
        options: playlistDownloadModeOptions,
        value: 'standard'
    });
    const downloadModeSection = playlistDownloadMode.section;
    const downloadModeSelect = playlistDownloadMode.select;
    panel.appendChild(downloadModeSection);

    const syncAtmosFolderVisibility = () => {
        const selectedMode = String(downloadModeSelect?.value || 'standard').trim().toLowerCase();
        const hasPlaylistAtmosMode = selectedMode === 'dual_quality' || selectedMode === 'atmos_only';
        const shouldShowAtmosFolder = hasPlaylistAtmosMode;

        atmosFolderSection.hidden = !shouldShowAtmosFolder;
        atmosFolderSelect.disabled = !shouldShowAtmosFolder;
        if (hasPlaylistAtmosMode) {
            atmosFolderHint.textContent = 'Used when monitored playlist download mode includes Atmos.';
        } else {
            atmosFolderHint.textContent = 'Used when download mode includes Atmos (Dual quality or Atmos only).';
        }
    };
    const syncCustomEngineOrderVisibility = () => {
        customEngineOrder.section.hidden = String(engineSelect?.value || '').trim().toLowerCase() !== 'custom';
    };
    engineSelect?.addEventListener('change', syncCustomEngineOrderVisibility);
    syncCustomEngineOrderVisibility();

    downloadModeSelect.addEventListener('change', syncAtmosFolderVisibility);
    engineSelect.addEventListener('change', syncAtmosFolderVisibility);
    syncAtmosFolderVisibility();

    const syncModeSection = document.createElement('div');
    syncModeSection.className = 'playlist-settings-section';
    const syncModeTitle = document.createElement('div');
    syncModeTitle.className = 'playlist-settings-section-title';
    syncModeTitle.textContent = 'Sync behavior';
    const syncModeSelect = document.createElement('select');
    syncModeSelect.className = 'form-select ps-sync-mode-select';
    syncModeSelect.id = `ps-sync-mode-${source}-${sourceId}`;
    [
        { value: 'mirror', label: 'Mirror source playlist (replace tracks)' },
        { value: 'append', label: 'Append new tracks only (keep existing)' }
    ].forEach(({ value, label }) => {
        const option = document.createElement('option');
        option.value = value;
        option.textContent = label;
        syncModeSelect.appendChild(option);
    });
    syncModeSection.appendChild(syncModeTitle);
    syncModeSection.appendChild(syncModeSelect);
    panel.appendChild(syncModeSection);

    const artworkSection = document.createElement('div');
    artworkSection.className = 'playlist-settings-section';
    const artworkTitle = document.createElement('div');
    artworkTitle.className = 'playlist-settings-section-title';
    artworkTitle.textContent = 'Playlist artwork';
    const artworkToggleRow = document.createElement('label');
    artworkToggleRow.className = 'checkbox-group';
    artworkToggleRow.innerHTML = `
        <input type="checkbox" class="ps-update-artwork" checked />
        <span>Update playlist artwork during sync</span>
    `;
    artworkSection.appendChild(artworkTitle);
    artworkSection.appendChild(artworkToggleRow);
    const artworkReuseRow = document.createElement('label');
    artworkReuseRow.className = 'checkbox-group';
    artworkReuseRow.innerHTML = `
        <input type="checkbox" class="ps-reuse-saved-artwork" />
        <span>Keep and reuse saved artwork when source art changes</span>
    `;
    artworkSection.appendChild(artworkReuseRow);
    panel.appendChild(artworkSection);

    // Section: Routing rules
    const rulesSection = document.createElement('div');
    rulesSection.className = 'playlist-settings-section playlist-rule-section';
    const rulesHeader = document.createElement('div');
    rulesHeader.className = 'playlist-settings-title-row';
    const rulesTitle = document.createElement('div');
    rulesTitle.className = 'playlist-settings-section-title';
    rulesTitle.textContent = 'Track routing rules';
    const rulesCount = document.createElement('span');
    rulesCount.className = 'playlist-settings-rule-count';
    rulesHeader.appendChild(rulesTitle);
    rulesHeader.appendChild(rulesCount);
    const rulesHint = document.createElement('div');
    rulesHint.className = 'playlist-settings-help';
    rulesHint.textContent = 'Send matching tracks to a specific destination folder.';
    const rulesColumns = document.createElement('div');
    rulesColumns.className = 'routing-rule-columns';
    rulesColumns.innerHTML = `
        <span>Field</span>
        <span>Match</span>
        <span>Value</span>
        <span>Destination</span>
        <span></span>
    `;
    const rulesList = document.createElement('div');
    rulesList.className = 'routing-rules-list';
    const rulesEmpty = document.createElement('div');
    rulesEmpty.className = 'routing-rules-empty';
    rulesEmpty.textContent = 'No routing rules yet.';

    const refreshRoutingRuleState = () => {
        const count = rulesList.querySelectorAll('.routing-rule-row').length;
        rulesCount.textContent = count === 1 ? '1 rule' : `${count} rules`;
        rulesEmpty.hidden = count > 0;
    };
    const syncExplicitOptionAvailability = (explicitSelect) => {
        const options = Array.from(explicitSelect.options);
        if (explicitModesAvailable.size <= 0) {
            options.forEach((option) => {
                option.disabled = false;
            });
            return;
        }
        options.forEach((option) => {
            option.disabled = !explicitModesAvailable.has(option.value);
        });
        if (explicitSelect.selectedOptions[0]?.disabled) {
            const firstEnabled = options.find((option) => !option.disabled);
            if (firstEnabled) {
                explicitSelect.value = firstEnabled.value;
            }
        }
    };
    const applyRoutingFieldPresentation = ({
        field,
        normalizeField,
        getOps,
        operatorSelect,
        choiceSelect,
        explicitSelect,
        defaultChoiceValue,
        populateValueChoice
    }) => {
        const normalizedField = normalizeField(field);
        const previousOperator = operatorSelect.value;
        const ops = getOps(normalizedField);
        operatorSelect.innerHTML = ops.map(([value, label]) => `<option value="${escapeHtml(value)}">${escapeHtml(label)}</option>`).join('');
        operatorSelect.value = ops.some(([value]) => value === previousOperator)
            ? previousOperator
            : ops[0][0];

        const isExplicit = normalizedField === 'explicit';
        choiceSelect.hidden = isExplicit;
        choiceSelect.disabled = isExplicit;
        explicitSelect.hidden = !isExplicit;
        explicitSelect.disabled = !isExplicit;
        operatorSelect.disabled = isExplicit;
        operatorSelect.style.opacity = isExplicit ? '0.5' : '';

        if (!isExplicit) {
            populateValueChoice(normalizedField, choiceSelect.value || defaultChoiceValue);
            explicitSelect.value = operatorSelect.value === 'is_false' ? 'is_false' : 'is_true';
            return;
        }

        syncExplicitOptionAvailability(explicitSelect);
        operatorSelect.value = explicitSelect.value === 'is_false' ? 'is_false' : 'is_true';
    };
    const bindRoutingFieldPresentationHandlers = ({
        fieldSelect,
        operatorSelect,
        choiceSelect,
        explicitSelect,
        currentField,
        normalizeField,
        getOps,
        defaultChoiceValue,
        populateValueChoice
    }) => {
        const applyFieldPresentation = (field) => {
            applyRoutingFieldPresentation({
                field,
                normalizeField,
                getOps,
                operatorSelect,
                choiceSelect,
                explicitSelect,
                defaultChoiceValue,
                populateValueChoice
            });
        };

        fieldSelect.addEventListener('change', function() {
            applyFieldPresentation(this.value);
        });

        explicitSelect.addEventListener('change', function() {
            if (fieldSelect.value === 'explicit') {
                operatorSelect.value = this.value === 'is_false' ? 'is_false' : 'is_true';
            }
        });

        applyFieldPresentation(currentField);
    };

    function buildRuleRow(rule) {
        const supportedFields = ['artist', 'title', 'album', 'genre', 'year', 'explicit'];
        const fieldLabels = {
            artist: 'Artist',
            title: 'Title',
            album: 'Album',
            genre: 'Genre',
            year: 'Year',
            explicit: 'Explicit'
        };
        const normalizeField = (value) => {
            const normalized = String(value || '').trim().toLowerCase();
            return supportedFields.includes(normalized) ? normalized : 'artist';
        };
        const getOps = (field) => {
            switch (field) {
                case 'explicit':
                    return [['is_true', 'explicit only'], ['is_false', 'clean only']];
                case 'year':
                    return [['equals', 'equals'], ['gte', 'at least'], ['lte', 'at most']];
                default:
                    return [['contains', 'contains'], ['equals', 'equals'], ['starts_with', 'starts with']];
            }
        };
        const getFieldValues = (field, currentValue) => {
            const baseValues = Array.isArray(routingFieldValues[field]) ? routingFieldValues[field] : [];
            const normalizedCurrentValue = String(currentValue || '').trim();
            if (!normalizedCurrentValue) {
                return [...baseValues];
            }

            const exists = baseValues.some(value => value.localeCompare(normalizedCurrentValue, undefined, { sensitivity: 'base' }) === 0);
            return exists ? [...baseValues] : [normalizedCurrentValue, ...baseValues];
        };

        const currentField = normalizeField(rule?.conditionField);
        const conditionFieldOpts = supportedFields
            .map(f => `<option value="${escapeHtml(f)}" ${currentField === f ? 'selected' : ''}>${escapeHtml(fieldLabels[f] || f)}</option>`)
            .join('');
        const operatorOpts = getOps(currentField)
            .map(([v, l]) => `<option value="${escapeHtml(v)}" ${rule?.conditionOperator === v ? 'selected' : ''}>${escapeHtml(l)}</option>`)
            .join('');
        const folderRuleOpts = enabledFolders
            .map(f => `<option value="${escapeHtml(String(f.id || ''))}" ${rule?.destinationFolderId == f.id ? 'selected' : ''}>${escapeHtml(f.displayName || 'Folder')}</option>`)
            .join('');
        const normalizedValue = String(rule?.conditionValue || '').trim();
        const normalizedOperator = String(rule?.conditionOperator || '').trim().toLowerCase();

        const row = document.createElement('div');
        row.className = 'routing-rule-row';
        row.innerHTML = `
            <select class="rr-field" aria-label="Rule field">
                ${conditionFieldOpts}
            </select>
            <select class="rr-operator" aria-label="Rule operator">
                ${operatorOpts}
            </select>
            <div class="rr-value-wrap">
                <select class="rr-value rr-value-choice" aria-label="Rule value"></select>
                <select class="rr-value rr-value-explicit" aria-label="Explicit value">
                    <option value="is_true" ${normalizedOperator === 'is_true' ? 'selected' : ''}>Explicit tracks only</option>
                    <option value="is_false" ${normalizedOperator === 'is_false' ? 'selected' : ''}>Clean/non-explicit tracks only</option>
                </select>
            </div>
            <select class="rr-folder" aria-label="Destination folder">
                <option value="">No folder</option>
                ${folderRuleOpts}
            </select>
            <button class="routing-rule-remove" type="button" title="Remove rule"><i class="fa-solid fa-xmark"></i></button>`;

        const fieldSelect = row.querySelector('.rr-field');
        const operatorSelect = row.querySelector('.rr-operator');
        const choiceSelect = row.querySelector('.rr-value-choice');
        const explicitSelect = row.querySelector('.rr-value-explicit');

        function populateValueChoice(field, currentValue) {
            const values = getFieldValues(field, currentValue);
            const selectedValue = values.includes(currentValue) ? currentValue : values[0] || '';
            choiceSelect.innerHTML = '';

            if (values.length === 0) {
                choiceSelect.add(new Option('No playlist metadata values', ''));
                choiceSelect.value = '';
                choiceSelect.disabled = true;
                return;
            }

            const fragment = document.createDocumentFragment();
            for (const value of values) {
                fragment.appendChild(new Option(value, value));
            }
            choiceSelect.appendChild(fragment);
            choiceSelect.disabled = false;
            choiceSelect.value = selectedValue;
        }

        bindRoutingFieldPresentationHandlers({
            fieldSelect,
            operatorSelect,
            choiceSelect,
            explicitSelect,
            currentField,
            normalizeField,
            getOps,
            defaultChoiceValue: normalizedValue,
            populateValueChoice
        });

        row.querySelector('.routing-rule-remove').addEventListener('click', () => {
            row.remove();
            refreshRoutingRuleState();
        });
        return row;
    }

    (Array.isArray(existingRules) ? existingRules : []).forEach(rule => rulesList.appendChild(buildRuleRow(rule)));

    const addRuleBtn = document.createElement('button');
    addRuleBtn.className = 'btn btn-secondary action-btn btn-sm routing-rules-add-btn';
    addRuleBtn.type = 'button';
    addRuleBtn.textContent = 'Add routing rule';
    addRuleBtn.addEventListener('click', () => {
        rulesList.appendChild(buildRuleRow(null));
        refreshRoutingRuleState();
    });
    const applyGlobalBtn = document.createElement('button');
    applyGlobalBtn.className = 'btn btn-secondary action-btn btn-sm routing-rules-apply-global-btn';
    applyGlobalBtn.type = 'button';
    applyGlobalBtn.textContent = 'Apply globally';
    applyGlobalBtn.addEventListener('click', async () => {
        const rules = collectPlaylistRoutingRules(rulesList);
        try {
            applyGlobalBtn.disabled = true;
            const result = await fetchJson(`/api/library/playlists/${encodeURIComponent(source)}/${encodeURIComponent(sourceId)}/routing-rules/apply-globally`, {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify(rules)
            });
            const updated = Number(result?.playlistsUpdated || 0);
            showToast(`Applied globally to ${updated} monitored playlist${updated === 1 ? '' : 's'}.`);
        } catch (error) {
            showToast(`Apply globally failed: ${error.message}`, true);
        } finally {
            applyGlobalBtn.disabled = false;
        }
    });

    const rulesActions = document.createElement('div');
    rulesActions.className = 'routing-rules-actions';
    rulesActions.appendChild(addRuleBtn);
    rulesActions.appendChild(applyGlobalBtn);

    rulesSection.appendChild(rulesHeader);
    rulesSection.appendChild(rulesHint);
    rulesSection.appendChild(rulesColumns);
    rulesSection.appendChild(rulesList);
    rulesSection.appendChild(rulesEmpty);
    rulesSection.appendChild(rulesActions);
    refreshRoutingRuleState();
    panel.appendChild(rulesSection);

    // Section: Blocked track rules
    const blockedSection = document.createElement('div');
    blockedSection.className = 'playlist-settings-section playlist-rule-section';
    const blockedHeader = document.createElement('div');
    blockedHeader.className = 'playlist-settings-title-row';
    const blockedTitle = document.createElement('div');
    blockedTitle.className = 'playlist-settings-section-title';
    blockedTitle.textContent = 'Blocked track rules';
    const blockedCount = document.createElement('span');
    blockedCount.className = 'playlist-settings-rule-count';
    blockedHeader.appendChild(blockedTitle);
    blockedHeader.appendChild(blockedCount);
    const blockedHint = document.createElement('div');
    blockedHint.className = 'playlist-settings-help';
    blockedHint.textContent = 'Skip matching tracks before sync or download.';
    const blockedColumns = document.createElement('div');
    blockedColumns.className = 'routing-rule-columns blocked-rule-columns';
    blockedColumns.innerHTML = `
        <span>Field</span>
        <span>Match</span>
        <span>Value</span>
        <span></span>
    `;

    function buildBlockRuleRow(rule) {
        const supportedFields = ['artist', 'title', 'album', 'genre', 'year', 'explicit'];
        const fieldLabels = {
            artist: 'Artist',
            title: 'Title',
            album: 'Album',
            genre: 'Genre',
            year: 'Year',
            explicit: 'Explicit'
        };
        const normalizeField = (value) => {
            const normalized = String(value || '').trim().toLowerCase();
            return supportedFields.includes(normalized) ? normalized : 'artist';
        };
        const getFieldValues = (field, currentValue) => {
            const values = Array.isArray(routingFieldValues[field]) ? [...routingFieldValues[field]] : [];
            const normalizedCurrentValue = String(currentValue || '').trim();
            if (normalizedCurrentValue) {
                const exists = values.some(value => value.localeCompare(normalizedCurrentValue, undefined, { sensitivity: 'base' }) === 0);
                if (!exists) {
                    values.unshift(normalizedCurrentValue);
                }
            }
            return values;
        };

        const currentField = normalizeField(rule?.conditionField);
        const conditionFieldOpts = supportedFields
            .map(f => `<option value="${escapeHtml(f)}" ${currentField === f ? 'selected' : ''}>${escapeHtml(fieldLabels[f] || f)}</option>`)
            .join('');
        const operatorOpts = resolveRoutingOperatorOptions(currentField)
            .map(([v, l]) => `<option value="${escapeHtml(v)}" ${rule?.conditionOperator === v ? 'selected' : ''}>${escapeHtml(l)}</option>`)
            .join('');
        const normalizedValue = String(rule?.conditionValue || '').trim();
        const normalizedOperator = String(rule?.conditionOperator || '').trim().toLowerCase();

        const row = document.createElement('div');
        row.className = 'routing-rule-row block-rule-row';
        row.innerHTML = `
            <select class="br-field" aria-label="Block rule field">
                ${conditionFieldOpts}
            </select>
            <select class="br-operator" aria-label="Block rule operator">
                ${operatorOpts}
            </select>
            <div class="rr-value-wrap">
                <select class="rr-value br-value-choice" aria-label="Block rule value"></select>
                <select class="rr-value br-value-explicit" aria-label="Block explicit value">
                    <option value="is_true" ${normalizedOperator === 'is_true' ? 'selected' : ''}>Explicit tracks only</option>
                    <option value="is_false" ${normalizedOperator === 'is_false' ? 'selected' : ''}>Clean/non-explicit tracks only</option>
                </select>
            </div>
            <button class="routing-rule-remove" type="button" title="Remove rule"><i class="fa-solid fa-xmark"></i></button>`;

        const fieldSelect = row.querySelector('.br-field');
        const operatorSelect = row.querySelector('.br-operator');
        const choiceSelect = row.querySelector('.br-value-choice');
        const explicitSelect = row.querySelector('.br-value-explicit');

        function populateValueChoice(field, currentValue) {
            const values = getFieldValues(field, currentValue);
            choiceSelect.innerHTML = '';
            if (values.length === 0) {
                const option = document.createElement('option');
                option.value = '';
                option.textContent = 'No playlist metadata values';
                choiceSelect.appendChild(option);
                choiceSelect.value = '';
                choiceSelect.disabled = true;
                return;
            }

            values.forEach(value => {
                const option = document.createElement('option');
                option.value = value;
                option.textContent = value;
                choiceSelect.appendChild(option);
            });
            choiceSelect.disabled = false;
            choiceSelect.value = values.includes(currentValue) ? currentValue : values[0];
        }

        bindRoutingFieldPresentationHandlers({
            fieldSelect,
            operatorSelect,
            choiceSelect,
            explicitSelect,
            currentField,
            normalizeField,
            getOps: resolveRoutingOperatorOptions,
            defaultChoiceValue: normalizedValue,
            populateValueChoice
        });
        row.querySelector('.routing-rule-remove').addEventListener('click', () => {
            row.remove();
            refreshBlockRuleState();
        });
        return row;
    }

    const blockRulesList = document.createElement('div');
    blockRulesList.className = 'routing-rules-list';
    const blockRulesEmpty = document.createElement('div');
    blockRulesEmpty.className = 'routing-rules-empty';
    blockRulesEmpty.textContent = 'No blocked-track rules yet.';

    const refreshBlockRuleState = () => {
        const count = blockRulesList.querySelectorAll('.block-rule-row').length;
        blockedCount.textContent = count === 1 ? '1 rule' : `${count} rules`;
        blockRulesEmpty.hidden = count > 0;
    };

    (Array.isArray(existingBlockRules) ? existingBlockRules : []).forEach(rule => blockRulesList.appendChild(buildBlockRuleRow(rule)));

    const addBlockRuleBtn = document.createElement('button');
    addBlockRuleBtn.className = 'btn btn-secondary action-btn btn-sm routing-rules-add-btn';
    addBlockRuleBtn.type = 'button';
    addBlockRuleBtn.textContent = 'Add block rule';
    addBlockRuleBtn.addEventListener('click', () => {
        blockRulesList.appendChild(buildBlockRuleRow(null));
        refreshBlockRuleState();
    });

    blockedSection.appendChild(blockedHeader);
    blockedSection.appendChild(blockedHint);
    blockedSection.appendChild(blockedColumns);
    blockedSection.appendChild(blockRulesList);
    blockedSection.appendChild(blockRulesEmpty);
    blockedSection.appendChild(addBlockRuleBtn);
    refreshBlockRuleState();
    panel.appendChild(blockedSection);

    // Show modal
    if (!globalThis.DeezSpoTag?.ui?.showModal) {
        showToast('Settings panel unavailable', true);
        return;
    }

    // Pre-fill saved values after DOM is in the modal
    setTimeout(() => {
        const folderSel = panel.querySelector('.ps-folder-select');
        const atmosFolderSel = panel.querySelector('.ps-atmos-folder-select');
        const engineSel = panel.querySelector('.ps-engine-select');
        const downloadModeSel = panel.querySelector('.ps-download-mode-select');
        const syncModeSel = panel.querySelector('.ps-sync-mode-select');
        const artworkToggle = panel.querySelector('.ps-update-artwork');
        const artworkReuseToggle = panel.querySelector('.ps-reuse-saved-artwork');
        const syncArtworkToggles = (changedBy = null) => {
            if (!artworkToggle || !artworkReuseToggle) {
                return;
            }

            if (changedBy === 'update' && artworkToggle.checked) {
                artworkReuseToggle.checked = false;
            } else if (changedBy === 'reuse' && artworkReuseToggle.checked) {
                artworkToggle.checked = false;
            } else if (artworkToggle.checked && artworkReuseToggle.checked) {
                if (changedBy === 'reuse') {
                    artworkToggle.checked = false;
                } else {
                    artworkReuseToggle.checked = false;
                }
            }

            if (!artworkToggle.checked && !artworkReuseToggle.checked) {
                artworkToggle.checked = true;
            }
        };
        const storedFolderValue = stored.folderId ? String(stored.folderId) : '';
        if (folderSel) {
            folderSel.value = storedFolderValue;
            ensureSelectValueRepresented(folderSel, storedFolderValue, 'Folder');
        }
        const storedAtmosFolderValue = stored.atmosFolderId ? String(stored.atmosFolderId) : '';
        if (atmosFolderSel) {
            atmosFolderSel.value = storedAtmosFolderValue;
            ensureSelectValueRepresented(atmosFolderSel, storedAtmosFolderValue, 'Atmos folder');
        }
        const storedEngineValue = stored.preferredEngine || '';
        if (engineSel) {
            engineSel.value = storedEngineValue;
            ensureSelectValueRepresented(engineSel, storedEngineValue, 'Download engine');
        }
        syncCustomEngineOrderVisibility();
        if (downloadModeSel) downloadModeSel.value = stored.downloadVariantMode || 'standard';
        syncAtmosFolderVisibility();
        if (syncModeSel) syncModeSel.value = stored.syncMode || 'mirror';
        if (artworkToggle) artworkToggle.checked = stored.updateArtwork !== false;
        if (artworkReuseToggle) artworkReuseToggle.checked = stored.reuseSavedArtwork === true;
        if (artworkToggle && artworkReuseToggle) {
            artworkToggle.addEventListener('change', () => syncArtworkToggles('update'));
            artworkReuseToggle.addEventListener('change', () => syncArtworkToggles('reuse'));
            syncArtworkToggles(stored.reuseSavedArtwork === true ? 'reuse' : null);
        }
    }, 0);

    void trackCandidatesPromise.then(trackCandidatesResponse => {
        const hydratedIndexes = buildPlaylistTrackCandidateIndexes(trackCandidatesResponse);
        const hydratedValues = {
            artist: Array.from(hydratedIndexes.routingValueIndex.artist.values()).sort((a, b) => a.localeCompare(b, undefined, { sensitivity: 'base' })),
            title: Array.from(hydratedIndexes.routingValueIndex.title.values()).sort((a, b) => a.localeCompare(b, undefined, { sensitivity: 'base' })),
            album: Array.from(hydratedIndexes.routingValueIndex.album.values()).sort((a, b) => a.localeCompare(b, undefined, { sensitivity: 'base' })),
            genre: Array.from(hydratedIndexes.routingValueIndex.genre.values()).sort((a, b) => a.localeCompare(b, undefined, { sensitivity: 'base' })),
            year: Array.from(hydratedIndexes.routingValueIndex.year.values()).sort((a, b) => Number(b) - Number(a))
        };
        Object.entries(hydratedValues).forEach(([field, values]) => {
            routingFieldValues[field] = values;
        });
        explicitModesAvailable.clear();
        hydratedIndexes.explicitModesAvailable.forEach(mode => explicitModesAvailable.add(mode));
        panel.querySelectorAll('.rr-field, .br-field').forEach(fieldSelect => {
            fieldSelect.dispatchEvent(new Event('change'));
        });
    });

    const settingsResult = await globalThis.DeezSpoTag.ui.showModal({
        title: `Settings — ${playlistName}`,
        message: '',
        allowHtml: false,
        dialogClass: 'is-resizable playlist-settings-modal',
        contentElement: panel,
        buttons: [
            {
                label: 'Save',
                value: 'save',
                primary: true,
                busyLabel: 'Saving...',
                onClick: () => savePlaylistSettingsFromPanel({
                    panel,
                    source,
                    sourceId,
                    playlistPrefs: serverPrefs,
                    prefKey,
                    rulesList,
                    blockRulesList
                })
            },
            { label: 'Cancel', value: 'cancel' }
        ]
    });

    if (settingsResult?.value === 'save') {
        void refreshPlaylistSettingsViewsAfterSave();
    }
}

async function refreshPlaylistSettingsViewsAfterSave() {
    // Saved settings change folder/target/engine values that drive the cards, the source
    // filter and the badges, so the playlist view is rebuilt before anything else.
    await refreshAfterSuccessfulAction(() => loadPlaylistWatchlist(), 'playlist watchlist');

    const blockedPane = document.getElementById('watchlist-blocked-content');
    const blockedPaneVisible = blockedPane
        && (blockedPane.classList.contains('active') || blockedPane.classList.contains('show'));
    if (!blockedPaneVisible) {
        return;
    }

    await refreshAfterSuccessfulAction(() => loadPlaylistBlockedRules(), 'blocked rules');
}

async function savePlaylistSettingsFromPanel({
    panel,
    source,
    sourceId,
    playlistPrefs,
    prefKey,
    rulesList,
    blockRulesList
}) {
    const validationError = validatePlaylistSettingsPanel(rulesList, blockRulesList);
    if (validationError) {
        showToast(validationError, true);
        return false;
    }

    const values = collectPlaylistSettingsValues(panel);
    const rules = collectPlaylistRoutingRules(rulesList);
    const blockRules = collectPlaylistBlockRules(blockRulesList);
    try {
        // Save preferences
        await fetchJson('/api/library/playlists/preferences', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify([{
                source,
                sourceId,
                folderId: values.folderId,
                atmosFolderId: values.atmosFolderId,
                service: values.service,
                syncTargets: values.syncTargets,
                preferredEngine: values.preferredEngine,
                downloadEngineOrder: values.downloadEngineOrder,
                downloadVariantMode: values.downloadVariantMode,
                syncMode: values.syncMode,
                updateArtwork: values.updateArtwork,
                reuseSavedArtwork: values.reuseSavedArtwork
            }])
        });
        // Save routing rules
        await fetchJson(`/api/library/playlists/${encodeURIComponent(source)}/${encodeURIComponent(sourceId)}/routing-rules`, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(rules)
        });
        // Save blocked-track rules
        await fetchJson(`/api/library/playlists/${encodeURIComponent(source)}/${encodeURIComponent(sourceId)}/ignore-rules`, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(blockRules)
        });
        // Update local prefs
        const updatedPref = {
            folderId: values.folderId ? String(values.folderId) : '',
            atmosFolderId: values.atmosFolderId ? String(values.atmosFolderId) : '',
            service: values.service,
            syncTargets: values.syncTargets,
            preferredEngine: values.preferredEngine,
            downloadEngineOrder: values.downloadEngineOrder,
            downloadVariantMode: values.downloadVariantMode,
            syncMode: values.syncMode,
            updateArtwork: values.updateArtwork,
            reuseSavedArtwork: values.reuseSavedArtwork
        };
        storePlaylistPreference(source, sourceId, updatedPref);
        if (playlistPrefs && typeof playlistPrefs === 'object') {
            playlistPrefs[prefKey] = {
                ...playlistPrefs[prefKey],
                ...updatedPref
            };
        }
        showToast('Playlist settings saved.');
        return true;
    } catch (error) {
        showToast(`Save failed: ${error.message}`, true);
        return false;
    }
}

function collectPlaylistSettingsValues(panel) {
    const folderSel = panel.querySelector('.ps-folder-select');
    const atmosFolderSel = panel.querySelector('.ps-atmos-folder-select');
    const syncTargets = collectPlaylistSyncTargetsFromPanel(panel);
    const engineSel = panel.querySelector('.ps-engine-select');
    const downloadModeSel = panel.querySelector('.ps-download-mode-select');
    const syncModeSel = panel.querySelector('.ps-sync-mode-select');
    const artworkToggle = panel.querySelector('.ps-update-artwork');
    const artworkReuseToggle = panel.querySelector('.ps-reuse-saved-artwork');
    const normalizedArtwork = normalizePlaylistArtworkPreference(
        artworkToggle?.checked !== false,
        artworkReuseToggle?.checked === true);
    return {
        folderId: folderSel?.value ? Number(folderSel.value) : null,
        atmosFolderId: atmosFolderSel?.value ? Number(atmosFolderSel.value) : null,
        service: getPrimaryPlaylistSyncTarget(syncTargets),
        syncTargets,
        preferredEngine: engineSel?.value || '',
        downloadEngineOrder: String(engineSel?.value || '').trim().toLowerCase() === 'custom'
            ? collectWatchlistDownloadEngineOrder(panel)
            : null,
        downloadVariantMode: downloadModeSel?.value || 'standard',
        syncMode: syncModeSel?.value || 'mirror',
        updateArtwork: normalizedArtwork.updateArtwork,
        reuseSavedArtwork: normalizedArtwork.reuseSavedArtwork
    };
}

function collectPlaylistRoutingRules(rulesList) {
    return collectPlaylistRuleRows(rulesList, {
        rowSelector: '.routing-rule-row',
        fieldSelector: '.rr-field',
        operatorSelector: '.rr-operator',
        explicitSelector: '.rr-value-explicit',
        valueSelector: '.rr-value-choice',
        folderSelector: '.rr-folder',
        requireFolder: true
    });
}

function collectPlaylistBlockRules(blockRulesList) {
    return collectPlaylistRuleRows(blockRulesList, {
        rowSelector: '.block-rule-row',
        fieldSelector: '.br-field',
        operatorSelector: '.br-operator',
        explicitSelector: '.br-value-explicit',
        valueSelector: '.br-value-choice',
        requireFolder: false
    });
}

function collectPlaylistRuleRows(container, options) {
    const rules = [];
    container.querySelectorAll(options.rowSelector).forEach((row, idx) => {
        const field = row.querySelector(options.fieldSelector)?.value || 'artist';
        const explicitValue = row.querySelector(options.explicitSelector)?.value || 'is_true';
        let operator = row.querySelector(options.operatorSelector)?.value || 'contains';
        if (field === 'explicit') {
            operator = explicitValue === 'is_false' ? 'is_false' : 'is_true';
        }

        const value = field === 'explicit'
            ? ''
            : (row.querySelector(options.valueSelector)?.value || '').trim();
        const ruleFolder = options.folderSelector
            ? row.querySelector(options.folderSelector)?.value
            : '';
        if ((options.requireFolder && !ruleFolder) || (field !== 'explicit' && !value)) {
            return;
        }

        const rule = {
            conditionField: field,
            conditionOperator: operator,
            conditionValue: value,
            order: idx
        };
        if (options.requireFolder) {
            rule.destinationFolderId = Number(ruleFolder);
        }

        rules.push(rule);
    });
    return rules;
}

// Incomplete rows used to be dropped silently by collectPlaylistRuleRows, so the user's
// half-entered rule vanished without a message. Validate while the modal is still open.
function validatePlaylistRuleRows(container, options) {
    const rows = Array.from(container?.querySelectorAll?.(options.rowSelector) || []);
    for (const row of rows) {
        const field = row.querySelector(options.fieldSelector)?.value || 'artist';
        const value = String(row.querySelector(options.valueSelector)?.value || '').trim();
        if (field !== 'explicit' && !value) {
            return 'Every rule needs a value before saving.';
        }
        if (options.folderSelector && !row.querySelector(options.folderSelector)?.value) {
            return 'Every routing rule needs a destination folder before saving.';
        }
    }
    return null;
}

function validatePlaylistSettingsPanel(rulesList, blockRulesList) {
    return validatePlaylistRuleRows(rulesList, {
        rowSelector: '.routing-rule-row',
        fieldSelector: '.rr-field',
        valueSelector: '.rr-value-choice',
        folderSelector: '.rr-folder'
    }) || validatePlaylistRuleRows(blockRulesList, {
        rowSelector: '.block-rule-row',
        fieldSelector: '.br-field',
        valueSelector: '.br-value-choice'
    });
}

function getStoredPreferences(key) {
    try {
        const raw = localStorage.getItem(key);
        return raw ? JSON.parse(raw) : {};
    } catch {
        return {};
    }
}

function normalizePlaylistArtworkPreference(updateArtwork, reuseSavedArtwork) {
    if (reuseSavedArtwork === true) {
        return {
            updateArtwork: false,
            reuseSavedArtwork: true
        };
    }

    return {
        updateArtwork: true,
        reuseSavedArtwork: false
    };
}

function storePreferences(key, payload) {
    try {
        localStorage.setItem(key, JSON.stringify(payload));
    } catch {
        // Ignore storage failures.
    }
}

function toPlaylistPreferenceKey(item) {
    const source = String(item?.source || '').trim();
    const sourceId = String(item?.sourceId || '').trim();
    return source && sourceId ? `${source}:${sourceId}` : '';
}

// Drops cached preferences for playlists that no longer exist. Entries for monitored
// playlists - including explicitly edited ones - are kept untouched.
function pruneStoredPlaylistPreferences(monitoredKeys) {
    if (!(monitoredKeys instanceof Set)) {
        return getStoredPreferences('playlistWatchlist');
    }

    const prefs = getStoredPreferences('playlistWatchlist');
    let changed = false;
    Object.keys(prefs).forEach(key => {
        if (!monitoredKeys.has(key)) {
            delete prefs[key];
            changed = true;
        }
    });
    if (changed) {
        storePreferences('playlistWatchlist', prefs);
    }
    return prefs;
}

function setMonitoredPlaylistPreferenceKeys(items) {
    monitoredPlaylistPreferenceKeys = new Set(
        (Array.isArray(items) ? items : [])
            .map(toPlaylistPreferenceKey)
            .filter(Boolean));
    pruneStoredPlaylistPreferences(monitoredPlaylistPreferenceKeys);
    return monitoredPlaylistPreferenceKeys;
}

async function resolveMonitoredPlaylistPreferenceKeys() {
    if (monitoredPlaylistPreferenceKeys) {
        return monitoredPlaylistPreferenceKeys;
    }

    const items = await fetchJson('/api/library/playlists');
    return setMonitoredPlaylistPreferenceKeys(Array.isArray(items) ? items : []);
}

async function fetchPlaylistPreferences() {
    // Failure is propagated: callers that can display defaults must decide explicitly, not
    // receive an empty list that looks like "nothing is saved".
    const items = await fetchJson('/api/library/playlists/preferences');
    return Array.isArray(items) ? items : [];
}

async function fetchSinglePlaylistPreference(source, sourceId) {
    const normalizedSource = String(source || '').trim();
    const normalizedSourceId = String(sourceId || '').trim();
    if (!normalizedSource || !normalizedSourceId) {
        return null;
    }

    return fetchJsonOptional(`/api/library/playlists/preferences/${encodeURIComponent(normalizedSource)}/${encodeURIComponent(normalizedSourceId)}`);
}

function normalizePlaylistPreferenceMap(rawPrefs) {
    if (!rawPrefs || typeof rawPrefs !== 'object') {
        return {};
    }

    if (!Array.isArray(rawPrefs)) {
        return rawPrefs;
    }

    const mapped = {};
    rawPrefs.forEach(item => {
        if (!item?.source || !item.sourceId) {
            return;
        }

        const key = `${item.source}:${item.sourceId}`;
        const normalizedArtwork = normalizePlaylistArtworkPreference(
            item.updateArtwork !== false,
            item.reuseSavedArtwork === true);
        mapped[key] = {
            folderId: item.destinationFolderId == null ? '' : String(item.destinationFolderId),
            atmosFolderId: item.atmosDestinationFolderId == null ? '' : String(item.atmosDestinationFolderId),
            syncTargets: normalizePlaylistSyncTargets(item.syncTargets, item.service),
            service: getPrimaryPlaylistSyncTarget(item.syncTargets || [item.service]),
            preferredEngine: item.preferredEngine || '',
            downloadEngineOrder: item.downloadEngineOrder || null,
            downloadVariantMode: item.downloadVariantMode || 'standard',
            syncMode: item.syncMode || 'mirror',
            updateArtwork: normalizedArtwork.updateArtwork,
            reuseSavedArtwork: normalizedArtwork.reuseSavedArtwork
        };
    });
    return mapped;
}

async function hydrateSinglePlaylistPreference(source, sourceId) {
    const item = await fetchSinglePlaylistPreference(source, sourceId);
    if (!item?.source || !item.sourceId) {
        return {};
    }

    return normalizePlaylistPreferenceMap([item]);
}

// localStorage is only a cache. When the server has a value it wins; local values fill fields
// the server has no row for at all.
function mergePlaylistPreferenceSources(serverPreference, localPreference) {
    return {
        ...(localPreference && typeof localPreference === 'object' ? localPreference : {}),
        ...(serverPreference && typeof serverPreference === 'object' ? serverPreference : {})
    };
}

// Resolves the preferences a settings panel may display. A failed list request falls back to
// the single-preference endpoint; when both fail the panel must not open with defaults that a
// Save would write over the persisted settings.
async function resolvePlaylistPreferencesForSettings(playlistPrefs, source, sourceId) {
    if (!playlistPrefs) {
        return hydrateSinglePlaylistPreference(source, sourceId);
    }

    try {
        const resolved = playlistPrefs && typeof playlistPrefs.then === 'function'
            ? await playlistPrefs
            : playlistPrefs;
        if (resolved && typeof resolved === 'object' && resolved.__loadError) {
            throw new Error(String(resolved.__loadError));
        }
        const normalized = normalizePlaylistPreferenceMap(resolved);
        // The list request succeeded, so a missing row is authoritative: nothing is saved.
        return normalized;
    } catch (listError) {
        try {
            return { ...(await hydrateSinglePlaylistPreference(source, sourceId)) };
        } catch (singleError) {
            throw new Error(
                'Could not load saved playlist settings ('
                + `list request failed: ${listError?.message || listError}; `
                + `single preference request failed: ${singleError?.message || singleError}).`);
        }
    }
}

async function hydratePlaylistPreferences() {
    const serverPrefs = await fetchPlaylistPreferences();
    return normalizePlaylistPreferenceMap(serverPrefs);
}

function storePlaylistPreference(source, sourceId, updates) {
    const key = `${source}:${sourceId}`;
    const prefs = getStoredPreferences('playlistWatchlist');
    prefs[key] = { ...prefs[key], ...updates };
    storePreferences('playlistWatchlist', prefs);
}

function savePlaylistWatchlistPreferences() {
    const prefs = getStoredPreferences('playlistWatchlist');
    document.querySelectorAll('[data-playlist-folder]').forEach(select => {
        const source = select.dataset.playlistFolder;
        const sourceId = select.dataset.playlistId;
        const key = source && sourceId ? `${source}:${sourceId}` : '';
        if (key) {
            prefs[key] = { ...prefs[key], folderId: select.value || '' };
        }
    });
    const syncTargetsByKey = {};
    document.querySelectorAll('[data-playlist-sync-target]').forEach(input => {
        const source = input.dataset.playlistSyncTarget;
        const sourceId = input.dataset.playlistId;
        const key = source && sourceId ? `${source}:${sourceId}` : '';
        if (!key) {
            return;
        }

        syncTargetsByKey[key] = syncTargetsByKey[key] || [];
        if (input.checked) {
            syncTargetsByKey[key].push(String(input.value || '').trim().toLowerCase());
        }
    });
    Object.entries(syncTargetsByKey).forEach(([key, syncTargets]) => {
        prefs[key] = {
            ...prefs[key],
            syncTargets,
            service: getPrimaryPlaylistSyncTarget(syncTargets)
        };
    });
    document.querySelectorAll('[data-playlist-engine]').forEach(select => {
        const source = select.dataset.playlistEngine;
        const sourceId = select.dataset.playlistId;
        const key = source && sourceId ? `${source}:${sourceId}` : '';
        if (key) {
            prefs[key] = { ...prefs[key], preferredEngine: select.value || '' };
        }
    });
    document.querySelectorAll('[data-playlist-update-artwork]').forEach(input => {
        const source = input.dataset.playlistUpdateArtwork;
        const sourceId = input.dataset.playlistId;
        const key = source && sourceId ? `${source}:${sourceId}` : '';
        if (key) {
            prefs[key] = { ...prefs[key], updateArtwork: input.checked !== false };
        }
    });
    document.querySelectorAll('[data-playlist-reuse-artwork]').forEach(input => {
        const source = input.dataset.playlistReuseArtwork;
        const sourceId = input.dataset.playlistId;
        const key = source && sourceId ? `${source}:${sourceId}` : '';
        if (key) {
            prefs[key] = { ...prefs[key], reuseSavedArtwork: input.checked === true };
        }
    });
    Object.keys(prefs).forEach((key) => {
        const normalizedArtwork = normalizePlaylistArtworkPreference(
            prefs[key]?.updateArtwork !== false,
            prefs[key]?.reuseSavedArtwork === true);
        prefs[key] = {
            ...prefs[key],
            updateArtwork: normalizedArtwork.updateArtwork,
            reuseSavedArtwork: normalizedArtwork.reuseSavedArtwork
        };
    });
    storePreferences('playlistWatchlist', prefs);
    savePlaylistPreferencesToServer(prefs);
}

async function savePlaylistPreferencesToServer(prefs) {
    let monitoredKeys;
    try {
        monitoredKeys = await resolveMonitoredPlaylistPreferenceKeys();
    } catch (error) {
        // Without the monitored list we cannot tell a stale id from a real one, and the
        // all-or-nothing batch would fail as a whole. Refuse instead of guessing.
        showToast(`Playlist preferences save failed: could not verify monitored playlists (${error.message})`, true);
        return;
    }

    const skippedKeys = [];
    const payload = Object.entries(prefs || {})
        .filter(([key]) => {
            if (monitoredKeys.has(key)) {
                return true;
            }
            skippedKeys.push(key);
            return false;
        })
        .map(([key, value]) => {
            const parts = key.split(':');
            if (parts.length < 2) {
                return null;
            }
            const normalizedArtwork = normalizePlaylistArtworkPreference(
                value?.updateArtwork !== false,
                value?.reuseSavedArtwork === true);
            return {
                source: parts[0],
                sourceId: parts.slice(1).join(':'),
                folderId: value?.folderId ? Number(value.folderId) : null,
                atmosFolderId: value?.atmosFolderId ? Number(value.atmosFolderId) : null,
                service: value?.service || getPrimaryPlaylistSyncTarget(value?.syncTargets || []),
                syncTargets: normalizePlaylistSyncTargets(value?.syncTargets, value?.service),
                preferredEngine: value?.preferredEngine || null,
                updateArtwork: normalizedArtwork.updateArtwork,
                reuseSavedArtwork: normalizedArtwork.reuseSavedArtwork
            };
        })
        .filter(Boolean);

    if (skippedKeys.length > 0) {
        // The server list proves these entries are stale; drop them from the local cache too.
        pruneStoredPlaylistPreferences(monitoredKeys);
    }

    if (!payload.length) {
        showToast(skippedKeys.length > 0
            ? 'Playlist preferences saved; stale entries were removed.'
            : 'Playlist preferences saved.');
        return;
    }

    try {
        await fetchJson('/api/library/playlists/preferences', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify(payload)
        });
        showToast('Playlist preferences saved.');
    } catch (error) {
        showToast(`Playlist preferences save failed: ${error.message}`, true);
    }
}
async function refreshWatchlistToggle(button, artistIdValue) {
    let watching = false;
    try {
        const status = await fetchJson(`/api/library/watchlist/${artistIdValue}`);
        watching = status?.watching === true;
    } catch {
        // Allow toggling even if status lookup fails.
    }
    applyWatchlistToggleState(button, watching);
}

function applyWatchlistToggleState(button, watching, pending = false) {
    if (!button) {
        return;
    }

    button.textContent = watching ? 'Monitoring Artist' : 'Monitor Artist';
    button.classList.toggle('btn-secondary', watching);
    button.classList.toggle('btn-primary', !watching);
    button.classList.toggle('is-busy', pending);
    button.dataset.watching = watching ? 'true' : 'false';
    button.disabled = pending;
}

async function resolveWatchlistArtistName(artistIdValue) {
    const currentName = document.getElementById('artistName')?.textContent?.trim() || '';
    if (currentName && currentName !== 'Albums') {
        return currentName;
    }
    try {
        const artist = await fetchJsonOptional(`/api/library/artists/${artistIdValue}`);
        return artist?.name || currentName;
    } catch {
        return currentName;
    }
}

async function initWatchlistToggle() {
    const button = document.getElementById('watchlistToggle');
    const artistIdValue = document.querySelector('[data-artist-id]')?.dataset.artistId
        || resolveArtistIdFromPath(globalThis.location.pathname);
    if (!button || !artistIdValue) {
        return;
    }

    globalThis.DeezSpoTag = globalThis.DeezSpoTag || {};
    const toggle = async () => {
            const currentlyWatching = button.dataset.watching === 'true';
            const nextWatching = !currentlyWatching;
            applyWatchlistToggleState(button, nextWatching, true);
            try {
                if (currentlyWatching) {
                    await fetchJson(`/api/library/watchlist/${artistIdValue}`, { method: 'DELETE' });
                    showToast('Artist removed from watchlist.');
                    emitActivitiesLiveUpdate('watchlist', { action: 'remove', artistId: artistIdValue });
                } else {
                    const artistName = await resolveWatchlistArtistName(artistIdValue);
                    await fetchJson('/api/library/watchlist', {
                        method: 'POST',
                        headers: { 'Content-Type': 'application/json' },
                        body: JSON.stringify({ artistId: Number(artistIdValue), artistName })
                    });
                    showToast('Artist added to watchlist.');
                    emitActivitiesLiveUpdate('watchlist', { action: 'add', artistId: artistIdValue, artistName });
                }
                applyWatchlistToggleState(button, nextWatching, false);
            } catch (error) {
                applyWatchlistToggleState(button, currentlyWatching, false);
                showToast(`Watchlist update failed: ${error.message}`, true);
            }
        };
    globalThis.DeezSpoTag.LibraryWatchlist = { toggle };

    button.style.cursor = 'pointer';
    applyWatchlistToggleState(button, false, true);
    button.addEventListener('click', toggle);
    await refreshWatchlistToggle(button, artistIdValue);
}
