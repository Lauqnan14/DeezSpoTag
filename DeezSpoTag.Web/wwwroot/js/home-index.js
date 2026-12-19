function getTimeGreeting(date = new Date()) {
    const hour = date.getHours();
    if (hour < 5) return 'Good night';
    if (hour < 12) return 'Good morning';
    if (hour < 17) return 'Good afternoon';
    if (hour < 21) return 'Good evening';
    return 'Good night';
}

function setHomeGreeting() {
    const el = document.getElementById('home-greeting');
    if (!el) return;
    el.textContent = getTimeGreeting();
}
// Utility function to check if input is a valid URL (like deezspotag)
function isValidURL(string) {
    if (!string || typeof string !== 'string') {
        return false;
    }
    if (typeof URL.canParse === 'function' && !URL.canParse(string)) {
        return false;
    }
    if (!/^https?:\/\//i.test(string)) {
        return false;
    }
    const url = new URL(string);
    return url.protocol === 'http:' || url.protocol === 'https:';
}


const showToast = globalThis.HomeViewHelpers.showToast;

const HOME_TRENDING_SPOTIFY_SOURCE_ID = 'home-trending-songs';
const homeTrendingContextWarmupInFlight = new Map();
const spotifyHomeItemCache = new Map();
const homeTrendingWatchMetaCache = new Map();
let spotifyHomeItemSeq = 0;
let homeTrendingWatchSeq = 0;
let homeLoadRequestSeq = 0;
let spotifyHomeCategories = [];
let homeAppleCategories = [];
let homeYouTubeCategories = [];
let homeAudiomackCategories = [];
let homeAudiomackSections = [];
let homeAudiomackPlaylistsSections = [];
let homeAudiomackStatus = 'loading';
let homeAudiomackPlaylistsStatus = 'loading';
const homeCategoryStatus = { apple: 'loading', ytmusic: 'loading', spotify: 'loading', audiomack: 'loading' };
let homeYouTubeSections = [];
let homeYouTubeStatus = 'loading';
let homeYouTubeBrowseStatus = 'loading';
let homeAppleSections = [];
let homeAppleStatus = 'loading';
const homeAppleRefresh = {
    intervalMs: 8 * 60 * 60 * 1000,
    loadedAt: 0,
    retryAt: 0,
    inFlight: null,
    timer: null
};
let homeSpotifyStatus = 'loading';
let spotifyHomeSections = [];
let homeSpotifyAccountKey = '';
let homeSpotifyFeedStamp = 0;
let homeDeezerExploreCategories = null;
let homeTrendingProvider = 'spotify';
let homeLatestSections = [];
let homeBaseSections = [];
let homeTrendingRenderEntry = null;
const homeDeferredRowRenders = new Map();
let homeDeferredRowSeq = 0;
let homeDeferredRowObserver;
const homeTrendingPreviewState = {
    trackKey: null,
    button: null,
    queueButtons: [],
    queueIndex: -1
};
const homeDeezerPlaybackContextCache = new Map();
const homeDeezerPlaybackContextRequests = new Map();
const SEARCH_TAB_STORAGE_PREFIX = 'tabs:last:';
const SEARCH_TABLIST_ID = 'searchSourceTabs';
const SEARCH_SOURCE_TARGET_PREFIX = '#search-source-';
const VALID_SEARCH_SOURCES = new Set(['spotify', 'deezer', 'apple']);
const homeTrendingUnmappedCooldownUntil = new Map();
const HOME_TRENDING_UNMAPPED_RETRY_COOLDOWN_MS = 20000;
const HOME_TRENDING_MATCH_SECTION_KEY = 'home-trending-songs';
let homeTrendingMatcher = null;

// Lazy image loading with IntersectionObserver for faster initial render
const lazyImageObserver = new IntersectionObserver((entries) => {
    entries.forEach(entry => {
        if (entry.isIntersecting) {
            const el = entry.target;
            const bgUrl = el.dataset.lazyBg;
            if (bgUrl) {
                el.style.backgroundImage = `url('${bgUrl}')`;
                delete el.dataset.lazyBg;
            }
            lazyImageObserver.unobserve(el);
        }
    });
}, { rootMargin: '100px' }); // Load images 100px before they enter viewport

function observeLazyImages(container) {
    if (!container) return;
    const lazyElements = container.querySelectorAll('[data-lazy-bg]');
    lazyElements.forEach(el => lazyImageObserver.observe(el));
}

function getBrowserTimeZone() {
    const timeZone = Intl.DateTimeFormat?.().resolvedOptions?.().timeZone;
    return timeZone || 'America/New_York';
}

function getSpotifyUrlHelpers() {
    const helpers = globalThis.SpotifyUrlHelpers;
    if (helpers
        && typeof helpers.buildSpotifyWebUrl === 'function'
        && typeof helpers.parseSpotifyUrl === 'function'
        && typeof helpers.createDeezerSectionMatcher === 'function') {
        return helpers;
    }

    return {
        buildSpotifyWebUrl: () => '',
        parseSpotifyUrl: () => null,
        createDeezerSectionMatcher: () => ({
            start: async () => {}
        })
    };
}

const spotifyUrlHelpers = getSpotifyUrlHelpers();

async function openSpotifyItem(item) {
    if (!item) {
        return;
    }
    const itemType = (item.type || '').toLowerCase();
    if (itemType === 'category') {
        await openSpotifyBrowseCategory(item);
        return;
    }
    const url = spotifyUrlHelpers.buildSpotifyWebUrl(item.uri || '');
    const parsed = spotifyUrlHelpers.parseSpotifyUrl(url);
    const fallbackId = item.id || '';
    const fallbackType = itemType || '';
    const resolvedType = parsed?.type || fallbackType;
    const resolvedId = parsed?.id || fallbackId;

    if (resolvedType === 'artist' && resolvedId) {
        openSpotifyArtist(resolvedId, encodeURIComponent(item.name || ''));
        return;
    }
    if (resolvedType && resolvedId) {
        globalThis.location.href = `/Tracklist?id=${encodeURIComponent(resolvedId)}&type=${encodeURIComponent(resolvedType)}&source=spotify`;
        return;
    }
    showToast('Spotify item unavailable in-app (missing id/type).', 'warning');
}

async function openSpotifyBrowseCategory(item) {
    const id = item.categoryId || item.id || '';
    const uri = item.uri || '';
    const title = item.name || '';
    if (!id && !uri) {
        return;
    }

    const params = new URLSearchParams();
    if (id) params.set('categoryId', id);
    if (uri) params.set('uri', uri);
    if (title) params.set('title', title);
    globalThis.location.href = `/Spotify/Browse?${params.toString()}`;
}

const setHomeTrendingPreviewButtonState = globalThis.HomeViewHelpers.setHomeTrendingPreviewButtonState;

function setHomeTrendingPlaybackState(button, state) {
    globalThis.HomeViewHelpers.setHomeTrendingPlaybackState(button, state);
}

function clearHomeTrendingPreviewButton() {
    if (!homeTrendingPreviewState.button) {
        return;
    }
    setHomeTrendingPreviewButtonState(homeTrendingPreviewState.button, false);
    homeTrendingPreviewState.button = null;
}

function getHomePlaybackSession() {
    const player = globalThis.DeezerUnifiedPlayback;
    if (!player || typeof player.getSession !== 'function') {
        return null;
    }
    return player.getSession();
}

function getHomeTrendingPlaybackButtons() {
    return Array.from(
        document.querySelectorAll('#home-sections .home-top-song-item__play[data-home-trending-track="true"]')
    );
}

function isConnectedHomeTrendingPlaybackButton(button) {
    return button instanceof HTMLElement
        && button.isConnected
        && button.matches('.home-top-song-item__play[data-home-trending-track="true"]');
}

function findHomeTrendingButtonByDatasetValue(buttons, key, value) {
    const expected = String(value || '').trim();
    if (!expected) {
        return null;
    }

    return buttons.find((button) => String(button.dataset?.[key] || '').trim() === expected) || null;
}

function findHomeTrendingButtonBySourceKey(buttons, sourceKey) {
    const key = String(sourceKey || '').trim();
    if (!key) {
        return null;
    }

    const lowerKey = key.toLowerCase();
    if (lowerKey.startsWith('preview:')) {
        return findHomeTrendingButtonByDatasetValue(buttons, 'previewUrl', key.slice('preview:'.length))
            || findHomeTrendingButtonByDatasetValue(buttons, 'preview', key.slice('preview:'.length));
    }

    if (lowerKey.startsWith('apple:')) {
        const [, type, id] = key.split(':');
        return buttons.find(button => button.dataset.appleType === type && button.dataset.appleId === id) || null;
    }

    if (lowerKey.startsWith('youtube:')) {
        return findHomeTrendingButtonByDatasetValue(buttons, 'youtubeId', key.slice('youtube:'.length));
    }

    if (lowerKey.startsWith('source:')) {
        return findHomeTrendingButtonByDatasetValue(buttons, 'spotifyUrl', key.slice('source:'.length));
    }

    if (lowerKey.startsWith('audiomack:')) {
        const rest = key.slice('audiomack:'.length);
        const byUrl = findHomeTrendingButtonByDatasetValue(buttons, 'audiomackUrl', rest);
        if (byUrl) {
            return byUrl;
        }
        // Fallback sourceKey form is audiomack:{title}:{artist}.
        const separator = rest.indexOf(':');
        if (separator > 0) {
            const wantedTitle = normalizeHomeTrendingMatchText(rest.slice(0, separator));
            const wantedArtist = normalizeHomeTrendingMatchText(rest.slice(separator + 1));
            return buttons.find(button =>
                normalizeHomeTrendingMatchText(button.dataset?.trackTitle) === wantedTitle
                && normalizeHomeTrendingMatchText(button.dataset?.trackArtist).includes(wantedArtist)) || null;
        }
        return null;
    }

    return buttons.find((button) =>
        String(button.dataset?.spotifyUrl || '').trim() === key
        || String(button.dataset?.previewUrl || '').trim() === key
        || String(button.dataset?.deezerId || '').trim() === key) || null;
}

function normalizeHomeTrendingMatchText(value) {
    return String(value || '')
        .toLowerCase()
        .replace(/&/g, ' and ')
        .replace(/[^a-z0-9]+/g, ' ')
        .trim()
        .replace(/\s+/g, ' ');
}

function homeTrendingArtistMatchKey(value) {
    // Compare on the primary artist only: providers credit featuring and
    // additional artists inconsistently for the same track.
    const first = String(value || '')
        .split(/\s+feat\.?\s+/i)[0]
        .split(',')[0]
        .split('&')[0]
        .split(';')[0];
    return normalizeHomeTrendingMatchText(first);
}

function findHomeTrendingButtonByTrackIdentity(buttons, sourceButton) {
    // Cross-platform restore: the detached button that started playback
    // still carries its track title/artist datasets, and every provider's
    // trending buttons expose the same fields. Matching on normalized
    // title + primary artist finds the same track in another platform's
    // list even when deezer/source ids differ or are not mapped yet.
    const wantedTitle = normalizeHomeTrendingMatchText(sourceButton?.dataset?.trackTitle);
    if (!wantedTitle) {
        return null;
    }

    const wantedArtist = homeTrendingArtistMatchKey(sourceButton?.dataset?.trackArtist);
    return buttons.find(button =>
        normalizeHomeTrendingMatchText(button.dataset?.trackTitle) === wantedTitle
        && (!wantedArtist || homeTrendingArtistMatchKey(button.dataset?.trackArtist) === wantedArtist)) || null;
}

function findHomeTrendingPlaybackButtonFromSession(session) {
    if (!session) {
        return null;
    }

    const sessionButton = session.button;
    if (isConnectedHomeTrendingPlaybackButton(sessionButton)) {
        return sessionButton;
    }

    const buttons = getHomeTrendingPlaybackButtons();
    if (!buttons.length) {
        return null;
    }

    const deezerButton = findHomeTrendingButtonByDatasetValue(buttons, 'deezerId', session.deezerId);
    if (deezerButton) {
        return deezerButton;
    }

    const sourceKeyButton = findHomeTrendingButtonBySourceKey(buttons, session.sourceKey);
    if (sourceKeyButton) {
        return sourceKeyButton;
    }

    return findHomeTrendingButtonByTrackIdentity(buttons, sessionButton);
}

function syncHomeTrendingPlaybackFromSession() {
    const session = getHomePlaybackSession();
    const isHomeSession = String(session?.page || '').trim().toLowerCase() === 'home';
    if (!isHomeSession) {
        clearHomeTrendingPreviewButton();
        resetHomeTrendingQueue();
        return;
    }

    const playButton = findHomeTrendingPlaybackButtonFromSession(session);
    if (!playButton) {
        clearHomeTrendingPreviewButton();
        resetHomeTrendingQueue();
        return;
    }

    const nextState = session?.playing ? 'playing' : 'requested';
    setHomeTrendingPlaybackState(playButton, nextState);
    homeTrendingPreviewState.button = playButton;
    homeTrendingPreviewState.trackKey = String(session?.key || '').trim() || null;
    seedHomeTrendingQueue(playButton);
}

function resolveHomeTrendingPlayButton(target) {
    if (!target) {
        return null;
    }
    if (target.classList?.contains('home-top-song-item__play')) {
        return target;
    }
    const nested = target.querySelector?.('.home-top-song-item__play');
    if (nested) {
        return nested;
    }
    const row = target.closest?.('.home-top-song-item');
    return row ? row.querySelector('.home-top-song-item__play') : null;
}

function buildHomeTrendingPlaybackQueue(startButton) {
    const section = startButton?.closest?.('.home-section');
    if (!section) {
        return [];
    }
    return Array.from(section.querySelectorAll('.home-top-song-item__play'))
        .filter((button) => {
            if (!(button instanceof HTMLElement)) {
                return false;
            }
            if (!button.isConnected) {
                return false;
            }
            const deezerId = (button.dataset?.deezerId || '').trim();
            const spotifyUrl = (button.dataset?.spotifyUrl || '').trim();
            const previewUrl = (button.dataset?.previewUrl || '').trim();
            return Boolean(deezerId || spotifyUrl || previewUrl);
        });
}

function resetHomeTrendingQueue() {
    homeTrendingPreviewState.queueButtons = [];
    homeTrendingPreviewState.queueIndex = -1;
}

function seedHomeTrendingQueue(startButton) {
    const queue = buildHomeTrendingPlaybackQueue(startButton);
    if (!queue.length) {
        resetHomeTrendingQueue();
        return;
    }
    homeTrendingPreviewState.queueButtons = queue;
    const index = queue.indexOf(startButton);
    homeTrendingPreviewState.queueIndex = Math.max(index, 0);
}

function getNextHomeTrendingQueueButton() {
    const queue = homeTrendingPreviewState.queueButtons;
    if (!Array.isArray(queue) || queue.length === 0) {
        return null;
    }

    for (let index = homeTrendingPreviewState.queueIndex + 1; index < queue.length; index++) {
        const candidate = queue[index];
        if (candidate?.isConnected) {
            homeTrendingPreviewState.queueIndex = index;
            return candidate;
        }
    }

    resetHomeTrendingQueue();
    return null;
}

function normalizeHomeDeezerPlaybackContext(payload) {
    return globalThis.HomeViewHelpers.normalizeHomeDeezerPlaybackContext(payload);
}

function hasHomeTrendingPlaybackContext(button) {
    if (!button?.dataset) {
        return false;
    }
    return Boolean(
        String(button.dataset.streamTrackId || '').trim()
        && String(button.dataset.trackToken || '').trim()
    );
}

async function warmHomeTrendingPlaybackContext(button, deezerId) {
    const normalizedId = String(deezerId || '').trim();
    if (!normalizedId || !button) {
        return null;
    }
    if (hasHomeTrendingPlaybackContext(button)) {
        button.dataset.mappingState = 'context-ready';
        return true;
    }

    if (homeTrendingContextWarmupInFlight.has(normalizedId)) {
        return await homeTrendingContextWarmupInFlight.get(normalizedId);
    }

    const warmupPromise = (async () => {
        try {
            const context = await fetchHomeDeezerPlaybackContext(normalizedId);
            if (context && globalThis.DeezerPlaybackContext && typeof globalThis.DeezerPlaybackContext.applyContextToElement === 'function') {
                globalThis.DeezerPlaybackContext.applyContextToElement(button, context);
                button.dataset.mappingState = 'context-ready';
                return true;
            }
        } catch {
            // Best-effort warmup.
        } finally {
            homeTrendingContextWarmupInFlight.delete(normalizedId);
        }
        if (button.dataset.mappingState !== 'context-ready') {
            button.dataset.mappingState = 'mapped';
        }
        return false;
    })();

    homeTrendingContextWarmupInFlight.set(normalizedId, warmupPromise);
    return await warmupPromise;
}

function buildHomeDeezerStreamUrl(deezerId, context) {
    return globalThis.HomeViewHelpers.buildHomeDeezerStreamUrl(deezerId, context);
}

async function fetchHomeDeezerPlaybackContext(deezerId) {
    return await globalThis.HomeViewHelpers.fetchHomeDeezerPlaybackContext(
        deezerId,
        homeDeezerPlaybackContextCache,
        homeDeezerPlaybackContextRequests
    );
}

function getDeezerPlaybackFacade() {
    const facade = globalThis.DeezerPlaybackFacade;
    if (!facade || typeof facade !== 'object') {
        return null;
    }
    if (typeof facade.resolveTrackBySpotifyUrl !== 'function') {
        return null;
    }
    if (typeof facade.resolvePlayableStreamUrl !== 'function') {
        return null;
    }
    if (typeof facade.resolvePlayablePreviewUrl !== 'function') {
        return null;
    }
    return facade;
}

function buildSpotifyTrackResolveRequestFromTrendingCard(button) {
    if (!button?.dataset) {
        return null;
    }

    const spotifyUrl = String(button.dataset.spotifyUrl || '').trim();
    const title = String(button.dataset.trackTitle || '').trim();
    const artist = String(button.dataset.trackArtist || '').trim();
    const album = String(button.dataset.trackAlbum || '').trim();
    const isrc = String(button.dataset.trackIsrc || '').trim();
    const durationMsRaw = Number.parseInt(String(button.dataset.trackDurationMs || '0'), 10);
    const durationMs = Number.isFinite(durationMsRaw) && durationMsRaw > 0 ? durationMsRaw : 0;

    if (!spotifyUrl || (!title && !artist && !album && !isrc && durationMs <= 0)) {
        return null;
    }

    return {
        link: spotifyUrl,
        title,
        artist,
        album,
        isrc,
        durationMs
    };
}

function isHomeTrendingMappingButtonVisible(button) {
    if (!(button instanceof HTMLElement)) {
        return false;
    }
    const rect = button.getBoundingClientRect();
    const viewportHeight = globalThis.innerHeight || document.documentElement.clientHeight || 0;
    return rect.bottom >= -120 && rect.top <= viewportHeight + 200;
}

function getHomeTrendingMappingButtons() {
    return Array.from(
        document.querySelectorAll('#home-trending .home-top-song-item__play[data-home-trending-track="true"][data-spotify-url]')
    );
}

function buildHomeTrendingResolveKey(button) {
    if (!button?.dataset) {
        return '';
    }
    return JSON.stringify([
        String(button.dataset.spotifyUrl || '').trim(),
        String(button.dataset.trackTitle || '').trim(),
        String(button.dataset.trackArtist || '').trim(),
        String(button.dataset.trackAlbum || '').trim(),
        String(button.dataset.trackIsrc || '').trim(),
        Number.parseInt(String(button.dataset.trackDurationMs || '0'), 10) || 0
    ]);
}

function isHomeTrendingResolveCoolingDown(resolveKey, nowMs) {
    if (!resolveKey) {
        return false;
    }
    const until = Number(homeTrendingUnmappedCooldownUntil.get(resolveKey) || 0);
    if (!Number.isFinite(until) || until <= 0) {
        return false;
    }
    if (until <= nowMs) {
        homeTrendingUnmappedCooldownUntil.delete(resolveKey);
        return false;
    }
    return true;
}

function computeWarmupVisibleLimit(queue, requestedLimit, defaults = {}) {
    const minBase = Number(defaults.minBase || 16);
    const maxCap = Number(defaults.maxCap || 24);
    const headroom = Number(defaults.headroom || 4);
    const visibleCount = queue.reduce((count, entry) => count + (entry.isVisible ? 1 : 0), 0);
    const adaptive = Math.max(minBase, visibleCount + headroom);
    const bounded = Math.max(1, Math.min(maxCap, adaptive));
    if (Number.isFinite(requestedLimit) && requestedLimit > 0) {
        return Math.max(1, Math.min(maxCap, Math.max(Math.trunc(requestedLimit), bounded)));
    }
    return bounded;
}

function computeHomeTrendingEffectiveLimit(visibleFirstOnly, limit, pending) {
    if (!visibleFirstOnly) {
        return limit > 0 ? Math.max(1, Math.trunc(limit)) : 0;
    }
    return computeWarmupVisibleLimit(pending, limit, { minBase: 16, maxCap: 24, headroom: 4 });
}

function getHomeTrendingMatcher() {
    if (homeTrendingMatcher) {
        return homeTrendingMatcher;
    }

    homeTrendingMatcher = spotifyUrlHelpers.createDeezerSectionMatcher({
        sectionKey: HOME_TRENDING_MATCH_SECTION_KEY,
        buildRequest: buildSpotifyTrackResolveRequestFromTrendingCard,
        onMatched: (button, deezerId) => {
            const resolveKey = buildHomeTrendingResolveKey(button);
            if (resolveKey) {
                homeTrendingUnmappedCooldownUntil.delete(resolveKey);
            }
            void warmHomeTrendingPlaybackContext(button, deezerId)
                .then(() => syncHomeTrendingPlaybackFromSession());
        },
        onUnmatched: (button) => {
            const resolveKey = buildHomeTrendingResolveKey(button);
            if (resolveKey) {
                homeTrendingUnmappedCooldownUntil.set(
                    resolveKey,
                    Date.now() + HOME_TRENDING_UNMAPPED_RETRY_COOLDOWN_MS
                );
            }
        }
    });
    return homeTrendingMatcher;
}

async function startHomeTrendingPlaylistStyleMatching(pending) {
    await getHomeTrendingMatcher().start(pending);
}

async function primeHomeTrendingTrackMappings(options = {}) {
    const limit = Number(options?.limit || 0);
    const visibleFirst = options?.visibleFirst !== false;
    const visibleFirstOnly = options?.visibleFirstOnly === true;

    const buttons = getHomeTrendingMappingButtons();
    if (buttons.length === 0) {
        return;
    }

    const nowMs = Date.now();
    const queue = buttons
        .map((button) => ({
            button,
            url: String(button.dataset.spotifyUrl || '').trim(),
            isVisible: isHomeTrendingMappingButtonVisible(button),
            resolveKey: buildHomeTrendingResolveKey(button)
        }))
        .filter((entry) => entry.url
            && !entry.button.dataset.deezerId
            && entry.button.dataset.mappingState !== 'mapping'
            && !isHomeTrendingResolveCoolingDown(entry.resolveKey, nowMs));

    if (queue.length === 0) {
        return;
    }

    if (visibleFirst) {
        queue.sort((left, right) => Number(right.isVisible) - Number(left.isVisible));
    }

    let pending = queue;
    if (visibleFirstOnly) {
        pending = pending.filter((entry) => entry.isVisible);
    }
    const effectiveLimit = computeHomeTrendingEffectiveLimit(visibleFirstOnly, limit, pending);
    if (effectiveLimit > 0) {
        pending = pending.slice(0, effectiveLimit);
    }

    await startHomeTrendingPlaylistStyleMatching(pending);
    // Deezer ids landed by warmup may be the match the playback sync needs
    // (e.g. after a platform switch re-rendered the list).
    syncHomeTrendingPlaybackFromSession();
}

function scheduleHomeTrendingTrackMappingWarmup() {
    void primeHomeTrendingTrackMappings({ visibleFirst: true });
}

async function resolveAudiomackTrendingButton(button) {
    const audiomackUrl = String(button?.dataset?.audiomackUrl || '').trim();
    const existingDeezerId = getValidHomeTrendingDeezerId(button);
    if (!button || !audiomackUrl || existingDeezerId) {
        return existingDeezerId;
    }

    try {
        const qs = new URLSearchParams({ url: audiomackUrl });
        const title = String(button.dataset.trackTitle || '').trim();
        const artist = String(button.dataset.trackArtist || '').trim();
        const album = String(button.dataset.trackAlbum || '').trim();
        const isrc = String(button.dataset.trackIsrc || '').trim();
        const durationMs = String(button.dataset.trackDurationMs || '').trim();
        if (title) qs.set('title', title);
        if (artist) qs.set('artist', artist);
        if (album) qs.set('album', album);
        if (isrc) qs.set('isrc', isrc);
        if (durationMs && Number(durationMs) > 0) qs.set('durationMs', durationMs);
        const response = await fetch(`/api/audiomack/resolve-deezer?${qs.toString()}`);
        const data = await response.json().catch(() => null);
        const deezerId = String(data?.deezerId || '').trim();
        if (response.ok && /^\d+$/.test(deezerId)) {
            button.dataset.deezerId = deezerId;
            const deezerAlbumId = String(data?.deezerAlbumId || '').trim();
            if (/^\d+$/.test(deezerAlbumId)) {
                button.dataset.deezerAlbumId = deezerAlbumId;
            }
            const deezerAlbumTitle = String(data?.deezerAlbumTitle || '').trim();
            if (deezerAlbumTitle) {
                button.dataset.trackAlbum = deezerAlbumTitle;
            }
            const deezerAlbumCoverUrl = String(data?.deezerAlbumCoverUrl || '').trim();
            if (deezerAlbumCoverUrl) {
                button.dataset.cover = deezerAlbumCoverUrl;
            }
            await warmHomeTrendingPlaybackContext(button, deezerId);
            return deezerId;
        }
    } catch {
        // Unmatched Audiomack songs stay visible but unplayable; playback
        // handlers surface the unavailable message instead of a wrong track.
    }

    return '';
}

function primeAudiomackTrendingTrackMappings() {
    const buttons = Array.from(document.querySelectorAll('#home-trending .home-top-song-item__play[data-home-trending-track="true"][data-audiomack-url]'))
        .filter(button => !getValidHomeTrendingDeezerId(button));
    if (!buttons.length) {
        return;
    }

    const visible = buttons.filter(isHomeTrendingMappingButtonVisible);
    const pending = (visible.length ? visible : buttons).slice(0, Math.max(visible.length + 4, 8));
    void (async () => {
        for (let index = 0; index < pending.length; index += 4) {
            await Promise.all(pending.slice(index, index + 4).map(button => resolveAudiomackTrendingButton(button)));
        }
        syncHomeTrendingPlaybackFromSession();
    })();
}

function buildHomeTrendingPlaybackRequest(playButton) {
    if (!playButton) {
        return null;
    }

    const deezerIdRaw = (playButton.dataset.deezerId || '').trim();
    const deezerId = /^\d+$/.test(deezerIdRaw) ? deezerIdRaw : '';
    const spotifyUrl = (playButton.dataset.spotifyUrl || '').trim();
    const previewUrlRaw = (playButton.dataset.previewUrl || '').trim();
    // For Spotify-sourced cards we should follow Deezer-matched playback behavior.
    const previewUrl = spotifyUrl ? '' : previewUrlRaw;
    const spotifyMetadata = buildSpotifyTrackResolveRequestFromTrendingCard(playButton);

    return {
        page: 'home',
        button: playButton,
        deezerId,
        spotifyUrl,
        previewUrl,
        spotifyMetadata,
        sourceKey: previewUrl || deezerId || spotifyUrl,
        cache: homeDeezerPlaybackContextCache,
        requests: homeDeezerPlaybackContextRequests,
        unavailableMessage: previewUrl ? 'Preview unavailable.' : 'Track not available for streaming.',
        startFailedMessage: 'Unable to start playback.',
        interruptedMessage: 'Playback interrupted.',
        onStateChange: (state, context) => {
            setHomeTrendingPlaybackState(playButton, state);
            if (state === 'requested' || state === 'playing') {
                homeTrendingPreviewState.button = playButton;
                homeTrendingPreviewState.trackKey = context?.session?.key || null;
                return;
            }
            if (homeTrendingPreviewState.button === playButton) {
                homeTrendingPreviewState.button = null;
            }
            const contextSessionKey = String(context?.session?.key || '').trim();
            if (contextSessionKey
                ? homeTrendingPreviewState.trackKey === contextSessionKey
                : homeTrendingPreviewState.button === null) {
                homeTrendingPreviewState.trackKey = null;
            }
        },
        getNextRequest: async () => {
            while (true) {
                const nextButton = getNextHomeTrendingQueueButton();
                if (!nextButton) {
                    resetHomeTrendingQueue();
                    return null;
                }
                const ready = await ensureHomeTrendingButtonReadyForPlayback(nextButton, {
                    notifyOnUnmatched: false
                });
                if (ready) {
                    return buildHomeTrendingPlaybackRequest(nextButton);
                }
            }
        },
        getPreviousRequest: async () => {
            const previousButton = getPreviousHomeTrendingQueueButton();
            if (!previousButton) {
                return null;
            }
            const ready = await ensureHomeTrendingButtonReadyForPlayback(previousButton, {
                notifyOnUnmatched: false
            });
            return ready ? buildHomeTrendingPlaybackRequest(previousButton) : null;
        }
    };
}

function getPreviousHomeTrendingQueueButton() {
    const queue = homeTrendingPreviewState.queueButtons;
    if (!Array.isArray(queue) || queue.length === 0) {
        return null;
    }

    for (let index = homeTrendingPreviewState.queueIndex - 1; index >= 0; index--) {
        const candidate = queue[index];
        if (candidate?.isConnected) {
            homeTrendingPreviewState.queueIndex = index;
            return candidate;
        }
    }

    return null;
}

function showHomeTrendingPlaybackMessage(message) {
    showToast(message, 'warning');
}

function getValidHomeTrendingDeezerId(button) {
    const deezerId = String(button?.dataset?.deezerId || '').trim();
    return /^\d+$/.test(deezerId) ? deezerId : '';
}

function ensureHomeTrendingButtonReadyForPlayback(playButton, options = {}) {
    if (!playButton) {
        return false;
    }

    const notifyOnUnmatched = options?.notifyOnUnmatched !== false;
    const spotifyUrl = String(playButton.dataset.spotifyUrl || '').trim();
    const previewUrl = String(playButton.dataset.previewUrl || '').trim();
    const existingDeezerId = String(playButton.dataset.deezerId || '').trim();
    if (getValidHomeTrendingDeezerId(playButton)) {
        return true;
    }
    if (existingDeezerId) {
        playButton.dataset.deezerId = '';
    }

    if (!spotifyUrl) {
        if (!previewUrl && notifyOnUnmatched) {
            showHomeTrendingPlaybackMessage('No Deezer match is available for this track.');
        }
        // Keep non-spotify, preview-only rows playable as a fallback.
        return Boolean(previewUrl);
    }

    if (notifyOnUnmatched) {
        const mappingState = String(playButton.dataset.mappingState || '').trim().toLowerCase();
        showHomeTrendingPlaybackMessage(mappingState === 'mapping'
            ? 'This track is still being prepared for playback.'
            : 'No Deezer match is available for this track.');
    }
    return false;
}

async function playHomeTrendingTrackInApp(button) {
    const playButton = resolveHomeTrendingPlayButton(button);
    if (!playButton) {
        return;
    }

    if (playButton.dataset.youtubeId) {
        return HomeViewHelpers.playYouTubeBrowse(playButton);
    }

    const player = globalThis.DeezerUnifiedPlayback;
    if (!player || typeof player.play !== 'function') {
        return;
    }

    if (playButton.dataset.audiomackUrl && !getValidHomeTrendingDeezerId(playButton)) {
        await resolveAudiomackTrendingButton(playButton);
    }

    const ready = ensureHomeTrendingButtonReadyForPlayback(playButton, {
        notifyOnUnmatched: true
    });
    if (!ready) {
        resetHomeTrendingQueue();
        return;
    }
    seedHomeTrendingQueue(playButton);

    const request = buildHomeTrendingPlaybackRequest(playButton);
    if (!request) {
        return;
    }

    await player.play(request);
}

function isMadeForYouSection(section) {
    if (!section) return false;
    const title = (section?.title || '').toString().trim().toLowerCase();
    if (title.includes('made for you')) {
        return true;
    }
    const candidates = [
        section?.id,
        section?.sectionId,
        section?.section_id,
        section?.key,
        section?.uri,
        section?.categoryId,
        section?.category_id
    ]
        .filter(Boolean)
        .map(val => String(val).toLowerCase());
    return candidates.some(val =>
        val.includes('made_for_you') ||
        val.includes('made-for-you') ||
        val.includes('madeforyou')
    );
}

// Unified search functionality (like deezspotag)
document.getElementById('unified-search-btn').addEventListener('click', function() {
    performUnifiedSearch();
});

// Enter key search
document.getElementById('unified-search').addEventListener('keypress', function(e) {
    if (e.key === 'Enter') {
        performUnifiedSearch();
    }
});

const searchInput = document.getElementById('unified-search');

const SEARCH_LINK_PLACEHOLDER = 'Search Deezer, Spotify, Tidal, Amazon and Apple Music tracks, albums, artists,... or paste Spotify/Apple Music/Boomplay/Tidal/Qobuz/Audiomack links';
const SUPPORTED_LINK_SOURCES = 'Spotify, Apple Music, Boomplay, Tidal, Qobuz, Bandcamp, Deezer, Audiomack';

function applySearchSourceState() {
    if (searchInput) {
        searchInput.placeholder = SEARCH_LINK_PLACEHOLDER;
    }
}

async function parseDeezerLink(input) {
    const response = await fetch(`/api/deezer/parse-link?url=${encodeURIComponent(input)}`);
    if (!response.ok) {
        throw new Error('Link parsing failed.');
    }
    const data = await response.json();
    if (data?.error) {
        throw new Error(data.error);
    }
    return data;
}

async function mapInputLinkToDeezer(input) {
    const response = await fetch(`/api/link-map/deezer?url=${encodeURIComponent(input)}`);
    if (!response.ok) {
        throw new Error(`Link mapping failed (${response.status}).`);
    }

    const payload = await response.json();
    if (!payload || typeof payload !== 'object') {
        throw new Error('Link mapping response was invalid.');
    }

    return payload;
}

function classifyExternalSource(parsedUrl) {
    if (!parsedUrl || !(parsedUrl instanceof URL)) {
        return '';
    }

    const hostname = (parsedUrl.hostname || '').toLowerCase();
    if (!hostname) {
        return '';
    }

    if (hostname === 'open.spotify.com' || hostname === 'spotify.com' || hostname.endsWith('.spotify.com')) {
        return 'spotify';
    }
    if (hostname === 'music.apple.com' || hostname === 'itunes.apple.com') {
        return 'apple';
    }
    if (hostname === 'youtube.com'
        || hostname === 'www.youtube.com'
        || hostname === 'music.youtube.com'
        || hostname === 'youtu.be'
        || hostname.endsWith('.youtube.com')) {
        return 'youtube';
    }
    if (hostname === 'boomplay.com' || hostname === 'www.boomplay.com' || hostname === 'm.boomplay.com' || hostname.endsWith('.boomplay.com')) {
        return 'boomplay';
    }
    if (hostname === 'soundcloud.com' || hostname.endsWith('.soundcloud.com') || hostname === 'on.soundcloud.com') {
        return 'soundcloud';
    }
    if (hostname === 'tidal.com' || hostname === 'listen.tidal.com' || hostname.endsWith('.tidal.com')) {
        return 'tidal';
    }
    if (hostname === 'qobuz.com' || hostname === 'www.qobuz.com' || hostname === 'open.qobuz.com' || hostname === 'play.qobuz.com' || hostname.endsWith('.qobuz.com')) {
        return 'qobuz';
    }
    if (hostname === 'pandora.com' || hostname === 'www.pandora.com' || hostname.endsWith('.pandora.com')) {
        return 'pandora';
    }
    if (hostname === 'bandcamp.com' || hostname.endsWith('.bandcamp.com')) {
        return 'bandcamp';
    }
    if (hostname === 'deezer.com' || hostname === 'www.deezer.com' || hostname.endsWith('.deezer.com') || hostname === 'deezer.page.link') {
        return 'deezer';
    }
    if (hostname === 'audiomack.com' || hostname === 'www.audiomack.com' || hostname.endsWith('.audiomack.com')) {
        return 'audiomack';
    }

    return '';
}

function isPlaylistLikeExternalUrl(parsedUrl, source) {
    if (!parsedUrl || !(parsedUrl instanceof URL) || !source) {
        return false;
    }

    const path = (parsedUrl.pathname || '').toLowerCase();
    switch (source) {
        case 'youtube':
            return path.includes('/playlist') || parsedUrl.searchParams.has('list');
        case 'spotify':
            return path.includes('/playlist/');
        case 'apple':
            return path.includes('/playlist/');
        case 'boomplay':
            return /\/playlists?\//i.test(path);
        case 'soundcloud':
            return path.includes('/sets/');
        case 'tidal':
            return path.includes('/playlist/') || path.includes('/mix/');
        case 'qobuz':
            return path.includes('/playlist/') || path.includes('/playlists/');
        case 'bandcamp':
            return path.includes('/album/');
        case 'pandora':
            return path.includes('/playlist/');
        case 'deezer':
            return path.includes('/playlist/');
        default:
            return false;
    }
}

const SPOTIFY_PLAYLIST_PATH_REGEX = /\/(?:intl-[a-z]{2}\/)?playlist\/([a-z0-9]+)/i;
const APPLE_PLAYLIST_WITH_SLUG_REGEX = /\/playlist\/[^/]+\/([^/?#]+)/i;
const APPLE_PLAYLIST_DIRECT_REGEX = /\/playlist\/([^/?#]+)/i;

function extractRegexGroup(input, regex) {
    return regex.exec(input)?.[1] ?? '';
}

function findPathSegmentAfter(pathSegments, segmentName) {
    const index = pathSegments.indexOf(segmentName);
    if (index < 0) {
        return '';
    }
    return pathSegments[index + 1] || '';
}

function normalizePathSegments(parsedUrl) {
    return (parsedUrl.pathname || '')
        .split('/')
        .filter(Boolean)
        .map(segment => segment.trim().toLowerCase())
        .filter(Boolean);
}

function extractExternalCollectionId(parsedUrl, source) {
    if (!parsedUrl || !(parsedUrl instanceof URL) || !source) {
        return '';
    }

    const pathSegments = normalizePathSegments(parsedUrl);

    if (source === 'youtube') {
        return (parsedUrl.searchParams.get('list') || '').trim();
    }
    if (source === 'spotify') {
        return extractRegexGroup(parsedUrl.pathname, SPOTIFY_PLAYLIST_PATH_REGEX);
    }
    if (source === 'apple') {
        return extractRegexGroup(parsedUrl.pathname, APPLE_PLAYLIST_WITH_SLUG_REGEX)
            || extractRegexGroup(parsedUrl.pathname, APPLE_PLAYLIST_DIRECT_REGEX);
    }
    if (source === 'soundcloud') {
        return findPathSegmentAfter(pathSegments, 'sets');
    }
    if (source === 'tidal') {
        return findPathSegmentAfter(pathSegments, 'playlist')
            || findPathSegmentAfter(pathSegments, 'mix');
    }
    if (source === 'qobuz') {
        return findPathSegmentAfter(pathSegments, 'playlist')
            || findPathSegmentAfter(pathSegments, 'playlists');
    }
    if (source === 'pandora') {
        if (pathSegments.includes('playlist')) {
            return pathSegments.at(-1) || '';
        }
        return '';
    }
    if (source === 'bandcamp') {
        return findPathSegmentAfter(pathSegments, 'album');
    }

    return '';
}

function buildExternalPlaylistRouteBySource(source, parsedUrl, sourceUrl) {
    if (source === 'youtube') {
        const listId = (parsedUrl.searchParams.get('list') || '').trim();
        if (!/^[A-Za-z0-9_-]{10,}$/.test(listId)) {
            return '';
        }
        return `/Tracklist?id=${encodeURIComponent(listId)}&type=playlist&source=youtube`;
    }

    if (source === 'spotify') {
        const playlistId = extractRegexGroup(parsedUrl.pathname, SPOTIFY_PLAYLIST_PATH_REGEX);
        if (!playlistId) {
            return '';
        }
        return `/Tracklist?id=${encodeURIComponent(playlistId)}&type=playlist&source=spotify`;
    }

    if (source === 'apple') {
        const playlistId = extractRegexGroup(parsedUrl.pathname, APPLE_PLAYLIST_WITH_SLUG_REGEX)
            || extractRegexGroup(parsedUrl.pathname, APPLE_PLAYLIST_DIRECT_REGEX);
        if (!playlistId) {
            return '';
        }
        return `/Tracklist?id=${encodeURIComponent(playlistId)}&type=playlist&source=apple&appleUrl=${encodeURIComponent(sourceUrl)}`;
    }

    if (source === 'tidal') {
        const collectionId = extractExternalCollectionId(parsedUrl, source);
        if (!collectionId) {
            return '';
        }
        return `/Tracklist?id=${encodeURIComponent(collectionId)}&type=playlist&source=tidal`;
    }

    const genericPlaylistSources = new Set(['soundcloud', 'qobuz', 'bandcamp', 'pandora']);
    if (!genericPlaylistSources.has(source)) {
        return '';
    }

    const collectionId = extractExternalCollectionId(parsedUrl, source) || 'playlist';
    return `/Tracklist?id=${encodeURIComponent(collectionId)}&type=playlist&source=${encodeURIComponent(source)}&externalUrl=${encodeURIComponent(sourceUrl)}`;
}

function tryBuildExternalPlaylistRoute(parsedUrl, originalInput) {
    if (!parsedUrl || !(parsedUrl instanceof URL)) {
        return '';
    }

    const source = classifyExternalSource(parsedUrl);
    const sourceUrl = (originalInput || parsedUrl.toString() || '').trim();
    if (!source || !sourceUrl || !isPlaylistLikeExternalUrl(parsedUrl, source)) {
        return '';
    }
    return buildExternalPlaylistRouteBySource(source, parsedUrl, sourceUrl);
}

function navigateToMappedDeezer(mapping) {
    if (mapping?.available !== true) {
        return false;
    }

    const deezerType = (mapping.deezerType || '').toString().trim().toLowerCase();
    const deezerId = (mapping.deezerId || '').toString().trim();
    const hasNumericDeezerId = /^\d+$/.test(deezerId);

    if (deezerType === 'artist' && hasNumericDeezerId) {
        globalThis.location.href = `/Artist?id=${encodeURIComponent(deezerId)}&source=deezer`;
        return true;
    }

    if (hasNumericDeezerId) {
        const tracklistType = deezerType || 'track';
        globalThis.location.href = `/Tracklist?id=${encodeURIComponent(deezerId)}&type=${encodeURIComponent(tracklistType)}&source=deezer`;
        return true;
    }

    return false;
}

function setUnifiedSearchButtonState(isLoading) {
    const searchBtn = document.getElementById('unified-search-btn');
    if (!searchBtn) {
        return;
    }
    searchBtn.textContent = isLoading ? 'Searching...' : 'Search';
    searchBtn.disabled = isLoading;
}

async function handleUnifiedSearchUrlInput(input, parsedUrl) {
    const source = classifyExternalSource(parsedUrl);

    if (source === 'youtube') {
        const response = await fetch(`/api/youtube/tracklist/parse-link?url=${encodeURIComponent(input)}`);
        const route = await response.json();
        if (!response.ok || !route.id || !route.type) throw new Error(route.error || 'Invalid YouTube Music link.');
        globalThis.location.href = `/Tracklist?id=${encodeURIComponent(route.id)}&type=${encodeURIComponent(route.type)}&source=ytmusic`;
        return true;
    }

    if (source === 'audiomack') {
        const response = await fetch(`/api/audiomack/parse-link?url=${encodeURIComponent(input)}`);
        const parsed = await response.json().catch(() => null);
        if (!response.ok || !parsed?.success || !parsed?.type || !parsed?.externalUrl) {
            throw new Error(parsed?.error || 'Invalid Audiomack link. Supported links are Audiomack song, album, and playlist URLs.');
        }
        const qs = new URLSearchParams({ id: parsed.id || '', type: parsed.type === 'song' ? 'track' : parsed.type, source: 'audiomack', externalUrl: parsed.externalUrl });
        globalThis.location.href = `/Tracklist?${qs.toString()}`;
        return true;
    }

    if (source === 'spotify') {
        const parsedSpotify = spotifyUrlHelpers.parseSpotifyUrl(input) || spotifyUrlHelpers.parseSpotifyUrl(parsedUrl.toString());
        if (!parsedSpotify?.type || !parsedSpotify?.id) {
            throw new Error('Invalid Spotify link.');
        }
        globalThis.location.href = `/Tracklist?id=${encodeURIComponent(parsedSpotify.id)}&type=${encodeURIComponent(parsedSpotify.type)}&source=spotify`;
        return true;
    }

    if (source === 'boomplay') {
        const response = await fetch(`/api/boomplay/parse-link?url=${encodeURIComponent(input)}`);
        if (!response.ok) {
            throw new Error(`Boomplay link parse failed (${response.status}).`);
        }

        const parsed = await response.json();
        const itemId = String(parsed?.id || '').trim();
        const itemType = String(parsed?.type || '').trim().toLowerCase();
        if (!itemId || !itemType || parsed?.error) {
            // Unresolved slug (no numeric mapping yet): the mobile API only speaks numeric
            // IDs and the web page is Cloudflare-gated for the server, so the bridge runs
            // once in the user's own browser — open the page there; one click of the
            // Boomplay Import bookmarklet hands the numeric ID to the app, which persists
            // it. Every later paste of this URL resolves sessionlessly.
            const failureCode = String(parsed?.error || '');
            const needsBridge = failureCode === 'boomplay_session_missing'
                || failureCode === 'boomplay_session_challenged'
                || failureCode === 'boomplay_item_unresolved';
            if (needsBridge) {
                const bridgeTab = window.open(input, '_blank');
                DeezSpoTag.ui.alert(bridgeTab
                    ? 'Boomplay page opened in a new tab — click "Boomplay Import" in your bookmarks bar there. This is one-time per playlist: the app saves the numeric ID, then fetches it without a session from then on.'
                    : 'Open this Boomplay page in your browser and click "Boomplay Import" in your bookmarks bar (drag it there once from Login → Boomplay → Session Verification). One-time per playlist; the numeric ID is remembered afterwards.',
                    { title: 'Search' });
                return true;
            }
            throw new Error(parsed?.message || parsed?.error || 'Boomplay link did not resolve to a supported item.');
        }

        globalThis.location.href = `/Tracklist?id=${encodeURIComponent(itemId)}&type=${encodeURIComponent(itemType)}&source=boomplay`;
        return true;
    }

    const externalPlaylistRoute = tryBuildExternalPlaylistRoute(parsedUrl, input);
    if (externalPlaylistRoute) {
        globalThis.location.href = externalPlaylistRoute;
        return true;
    }

    const hostname = (parsedUrl.hostname || '').toLowerCase();
    const isDeezerHost = hostname === 'deezer.com'
        || hostname === 'www.deezer.com'
        || hostname.endsWith('.deezer.com')
        || hostname === 'deezer.page.link';

    if (isDeezerHost) {
        const parsed = await parseDeezerLink(input);
        const deezerType = (parsed.type || '').toString().trim().toLowerCase();
        if (deezerType === 'artist') {
            globalThis.location.href = `/Artist?id=${encodeURIComponent(parsed.id)}&source=deezer`;
        } else {
            const typeValue = deezerType || 'track';
            globalThis.location.href = `/Tracklist?id=${encodeURIComponent(parsed.id)}&type=${encodeURIComponent(typeValue)}&source=deezer`;
        }
        return true;
    }

    const mapping = await mapInputLinkToDeezer(input);
    if (navigateToMappedDeezer(mapping)) {
        return true;
    }

    const sourceLabel = source || (mapping?.source || 'provided').toString();
    const message = `No in-app route found for ${sourceLabel} link. Supported link sources: ${SUPPORTED_LINK_SOURCES}.`;
    throw new Error(message);
}

async function performUnifiedSearch() {
    const input = document.getElementById('unified-search').value.trim();
    const type = 'track'; // Default to track search since dropdown is removed
    
    if (!input) {
        DeezSpoTag.ui.alert('Please enter a search term or URL', { title: 'Search' });
        return;
    }
    
    try {
        setUnifiedSearchButtonState(true);

        // Check if input is a URL (like deezspotag)
        if (isValidURL(input)) {
            const parsedUrl = new URL(input);
            const handled = await handleUnifiedSearchUrlInput(input, parsedUrl);
            if (handled) {
                return;
            }
            return;
        }

        console.log('Detected search term, redirecting to search results:', input);
        const searchParams = new URLSearchParams({
            term: input,
            type: type
        });

        const preferredSource = resolvePreferredSearchSourceForRedirect();
        if (preferredSource) {
            searchParams.set('source', preferredSource);
        }

        globalThis.location.href = `/Search?${searchParams.toString()}`;
    } catch (error) {
        console.error('Search/Download error:', error);
        DeezSpoTag.ui.alert(`Operation failed: ${error.message}`, { title: 'Search' });
    } finally {
        setUnifiedSearchButtonState(false);
    }
}

// The setting itself is owned by tab-preferences.js. The key list below stays local
// because this runs on the Home page and has to read the *Search* page's key, including
// canonical /Search and /search fallbacks when the current path differs.
function isRememberTabsEnabled() {
    return globalThis.TabPreferences?.isEnabled?.() !== false;
}

function buildSearchTabPreferenceKeys() {
    const keys = [];
    const currentPath = String(globalThis.location?.pathname || '').trim();
    if (currentPath) {
        keys.push(`${SEARCH_TAB_STORAGE_PREFIX}${currentPath}:searchSourceTabs`);
    }

    // Search page route is stable; include canonical fallback in case current path differs.
    keys.push(
        `${SEARCH_TAB_STORAGE_PREFIX}/Search:${SEARCH_TABLIST_ID}`,
        `${SEARCH_TAB_STORAGE_PREFIX}/search:${SEARCH_TABLIST_ID}`
    );
    return Array.from(new Set(keys));
}

function mapSearchTargetToSource(tabTarget) {
    const normalized = String(tabTarget || '').trim().toLowerCase();
    if (!normalized.startsWith(SEARCH_SOURCE_TARGET_PREFIX)) {
        return '';
    }

    const source = normalized.slice(SEARCH_SOURCE_TARGET_PREFIX.length);
    return VALID_SEARCH_SOURCES.has(source) ? source : '';
}

function resolvePreferredSearchSourceForRedirect() {
    if (!isRememberTabsEnabled()) {
        return 'spotify';
    }

    try {
        const keys = buildSearchTabPreferenceKeys();
        for (const key of keys) {
            const tabTarget = globalThis.localStorage?.getItem(key) || '';
            const source = mapSearchTargetToSource(tabTarget);
            if (source) {
                return source;
            }
        }
    } catch {
    }

    return 'spotify';
}

// Load popular content
function mergeSpotifySectionsIntoHomeSections(baseSections, spotifySections) {
    if (!Array.isArray(baseSections) || baseSections.length === 0) {
        return Array.isArray(spotifySections) ? [...spotifySections] : [];
    }
    if (!Array.isArray(spotifySections) || spotifySections.length === 0) {
        return [...baseSections];
    }

    const insertAfter = 'discover';
    const insertIndex = baseSections.findIndex((section) => {
        const title = (section?.title || '').toString().trim().toLowerCase();
        return title === insertAfter;
    });
    if (insertIndex >= 0) {
        return [
            ...baseSections.slice(0, insertIndex + 1),
            ...spotifySections,
            ...baseSections.slice(insertIndex + 1)
        ];
    }

    return [...baseSections, ...spotifySections];
}

function buildHomeRequestUrl(channel, refreshEnabled) {
    const baseUrl = channel ? `/api/home?channel=${encodeURIComponent(channel)}` : '/api/home';
    const requestUrl = new URL(baseUrl, globalThis.location.origin);
    if (refreshEnabled) {
        requestUrl.searchParams.set('refresh', '1');
    }
    if (!channel) {
        requestUrl.searchParams.set('timeZone', getBrowserTimeZone());
    }
    return requestUrl.toString();
}

async function fetchHomeSections(channel, refreshEnabled) {
    const requestUrl = buildHomeRequestUrl(channel, refreshEnabled);
    const response = await fetch(requestUrl, { cache: 'no-store' });
    if (!response.ok) {
        throw new Error(`HTTP error! status: ${response.status}`);
    }
    const data = await response.json();
    const sections = Array.isArray(data?.sections) ? data.sections : [];
    if (channel) {
        return sections;
    }

    // Deezer Explore only enriches the already-rendered Categories row. Fetch it out of band so
    // a slow or failed Explore response cannot hold the base feed (and Spotify rows) hostage.
    if (typeof fetchDeezerExploreCategories === 'function') {
        void fetchDeezerExploreCategories(refreshEnabled);
    }
    return sections;
}

async function fetchDeezerExploreCategories(refreshEnabled) {
    const requestId = homeLoadRequestSeq;
    try {
        const exploreSections = await fetchHomeSections('channels/explore', refreshEnabled);
        if (requestId !== homeLoadRequestSeq) return;
        const categoriesSection = exploreSections.find(section =>
            (section?.title || '').toString().trim().toLowerCase() === 'categories');
        if (!categoriesSection) return;
        homeDeezerExploreCategories = { ...categoriesSection, pagePath: 'channels/explore' };
        applyDeezerExploreCategories();
    } catch (error) {
        if (requestId !== homeLoadRequestSeq) return;
        console.warn('Deezer Explore categories unavailable:', error);
    }
}

function applyDeezerExploreCategories() {
    const restored = typeof homeDeezerExploreCategories === 'undefined' ? null : homeDeezerExploreCategories;
    if (!restored) return;
    const items = Array.isArray(restored.items) ? restored.items : [];
    homeLatestSections = homeLatestSections.map(section =>
        (section?.title || '').toString().trim().toLowerCase() === 'explore'
            ? restored
            : section);
    if (!items.length) return;
    const row = document.querySelector('#home-categories [data-deezer-items]');
    if (row) {
        row.dataset.deezerItems = encodeURIComponent(JSON.stringify(items));
        refreshHomeCategories();
    }
}

function renderHomeSectionsWithLazyImages(sections) {
    homeLatestSections = sections;
    renderHomeSections(sections);
    // Explore may have resolved before the base sections reached the page.
    applyDeezerExploreCategories();
    observeLazyImages(document.getElementById('home-sections'));
    observeHomeDeferredRows(document.getElementById('home-sections'));
    syncHomeTrendingPlaybackFromSession();
}

async function loadHomeData() {
    try {
        const requestId = ++homeLoadRequestSeq;
        const urlParams = new URLSearchParams(globalThis.location.search);
        const channel = urlParams.get('channel');
        const refresh = urlParams.get('refresh');
        const refreshEnabled = refresh === '1' || refresh === 'true' || refresh === 'yes';

        const spotifyPending = channel ? null : fetchSpotifyHomeEnhancements(refreshEnabled);
        // A refresh must not replace visible rows with a loading state. Keep the last successful
        // provider content until a new response is ready to take its place.
        const hasVisibleContent = homeLatestSections.length > 0;
        const retainedSections = hasVisibleContent ? homeLatestSections.slice() : [];
        homeLatestSections = [];
        if (!channel) {
            if (!hasVisibleContent) {
                homeBaseSections = [];
                spotifyHomeCategories = [];
                homeAppleStatus = 'loading';
                homeSpotifyStatus = 'loading';
                homeAppleCategories = [];
                homeYouTubeCategories = [];
                homeAudiomackCategories = [];
                homeAudiomackSections = [];
                homeAudiomackPlaylistsSections = [];
                homeAudiomackStatus = 'loading';
                homeAudiomackPlaylistsStatus = 'loading';
                homeCategoryStatus.apple = homeCategoryStatus.ytmusic = homeCategoryStatus.spotify = homeCategoryStatus.audiomack = 'loading';
            }
            void loadHomeCategories('apple', requestId);
            void loadHomeCategories('ytmusic', requestId);
            void loadAudiomackHome(requestId);
            // Use the server snapshot on opening; only an explicit page refresh revalidates it.
            // Scheduled refreshes also read the snapshot: the server worker owns freshness.
            void loadAppleHomeSections(requestId, refreshEnabled);
            void loadYouTubeHomeTrending(requestId);
            void loadYouTubeHomeSections(requestId);
        }

        // A refresh must keep the previous rows on screen until a replacement is ready; never
        // drop them into a blank or loading state while requests are in flight.
        if (hasVisibleContent) {
            renderHomeSectionsWithLazyImages(retainedSections);
        }

        // Spotify processing starts with the current base snapshot (possibly empty) so ready
        // provider rows never wait for /api/home. Each completion merges against the live base.
        const sections = homeBaseSections;
        if (spotifyPending) {
            void applySpotifyHomeEnhancements(spotifyPending, sections, requestId);
        }

        // Base handling is isolated in its own block: its `sections` local is separate from the
        // snapshot used by the early Spotify kickoff, and a base failure stays local to it.
        {
            try {
                const sections = await fetchHomeSections(channel, refreshEnabled);
                if (requestId !== homeLoadRequestSeq) {
                    return;
                }
                homeBaseSections = sections;
                console.log('Home data received:', { sectionsCount: sections.length });

                const hasSpotifyRows = typeof spotifyHomeSections !== 'undefined'
                    && Array.isArray(spotifyHomeSections) && spotifyHomeSections.length > 0;
                if (hasSpotifyRows) {
                    // Spotify may have already rendered while the base request was pending: merge
                    // the late base response with those rows instead of replacing them.
                    renderHomeSectionsWithLazyImages(mergeSpotifySectionsIntoHomeSections(sections, spotifyHomeSections));
                } else {
                    renderHomeSectionsWithLazyImages(sections);
                }
            } catch (error) {
                if (requestId !== homeLoadRequestSeq) {
                    return;
                }
                console.error('Error loading home data:', error);
                const container = document.getElementById('home-sections');
                const hasSpotifyRows = typeof spotifyHomeSections !== 'undefined'
                    && Array.isArray(spotifyHomeSections) && spotifyHomeSections.length > 0;
                const hasAppleRows = typeof homeAppleSections !== 'undefined'
                    && Array.isArray(homeAppleSections) && homeAppleSections.length > 0;
                const hasYouTubeRows = typeof homeYouTubeSections !== 'undefined'
                    && Array.isArray(homeYouTubeSections) && homeYouTubeSections.length > 0;
                if (container && !container.querySelector('.home-section')
                    && !hasSpotifyRows && !hasAppleRows && !hasYouTubeRows) {
                    // A base failure must not replace already successful provider content.
                    container.innerHTML = '<div class="empty-section">Failed to load home sections</div>';
                }
            }
        }
    } catch (error) {
        console.error('Error loading home data:', error);
    }
}

async function loadHomeCategories(provider, requestId) {
    try {
        const response = await fetch(`/api/${provider === 'apple' ? 'apple' : 'youtube'}/browse/categories`);
        const data = await response.json();
        if (requestId !== homeLoadRequestSeq) return;
        if (!response.ok || !data.success) throw new Error('Categories unavailable');
        const items = provider === 'apple' ? (data.categories || []) : (data.sections || []).flatMap(section => section.items || []);
        if (provider === 'apple') homeAppleCategories = items;
        else homeYouTubeCategories = items;
        homeCategoryStatus[provider] = 'ready';
    } catch {
        if (requestId !== homeLoadRequestSeq) return;
        homeCategoryStatus[provider] = 'error';
    }
    refreshHomeCategories();
}

function refreshHomeCategories() {
    const row = document.querySelector('#home-categories [data-deezer-items]');
    if (!row) return;
    row.innerHTML = renderHomeCategoryRows(JSON.parse(decodeURIComponent(row.dataset.deezerItems)));
}

async function loadAudiomackHome(requestId) {
    const timeZone = getBrowserTimeZone();
    const fetchAudiomack = async (path) => {
        const response = await fetch(`/api/audiomack/browse/${path}?timeZone=${encodeURIComponent(timeZone)}`, { cache: 'no-store' });
        const data = await response.json().catch(() => null);
        if (!response.ok || !data?.success) throw new Error(data?.error || 'Audiomack browse unavailable');
        return data;
    };
    try {
        const data = await fetchAudiomack('trending');
        if (requestId !== homeLoadRequestSeq) return;
        homeAudiomackSections = Array.isArray(data.sections) ? data.sections : [];
        homeAudiomackStatus = homeAudiomackSections.length ? 'ready' : 'error';
    } catch {
        if (requestId === homeLoadRequestSeq) homeAudiomackStatus = homeAudiomackSections.length ? 'ready' : 'error';
    }
    try {
        const data = await fetchAudiomack('playlists');
        if (requestId !== homeLoadRequestSeq) return;
        homeAudiomackPlaylistsSections = Array.isArray(data.sections) ? data.sections : [];
        homeAudiomackPlaylistsStatus = homeAudiomackPlaylistsSections.length ? 'ready' : 'error';
    } catch {
        if (requestId === homeLoadRequestSeq) homeAudiomackPlaylistsStatus = homeAudiomackPlaylistsSections.length ? 'ready' : 'error';
    }
    try {
        const data = await fetchAudiomack('categories');
        if (requestId === homeLoadRequestSeq) {
            homeAudiomackCategories = Array.isArray(data.categories) ? data.categories : [];
            homeCategoryStatus.audiomack = 'ready';
        }
    } catch {
        if (requestId === homeLoadRequestSeq) homeCategoryStatus.audiomack = homeAudiomackCategories.length ? 'ready' : 'error';
    }
    if (requestId !== homeLoadRequestSeq) return;
    refreshHomeCategories();
    if (homeLatestSections.length) refreshHomeProviderSections('audiomack');
    if (homeTrendingProvider === 'audiomack') refreshHomeTrendingSection();
}

function renderAudiomackHomeTrending() {
    if (homeAudiomackStatus !== 'ready') return `<div class="empty-section">${homeAudiomackStatus === 'loading' ? 'Loading Audiomack Trending Songs...' : 'Audiomack Trending Songs unavailable'}</div>`;
    const section = homeAudiomackSections.find(s => s.role === 'trending');
    return ((section?.items || []).map(item => renderHomeTrendingSongItem(item)).join('') || '<div class="empty-section">No Audiomack Trending Songs available</div>');
}

function renderAudiomackTopPlaylists() {
    let content;
    if (homeAudiomackPlaylistsStatus !== 'ready') {
        content = `<div class="empty-section">${homeAudiomackPlaylistsStatus === 'loading' ? 'Loading Audiomack Top Playlists...' : 'Audiomack Top Playlists unavailable'}</div>`;
    } else {
        const section = homeAudiomackPlaylistsSections.find(s => s.role === 'top-playlists');
        const items = section?.items || [];
        content = items.length ? renderDeferredHomeRow('home-row', items, renderHomeItem)
            : '<div class="empty-section">No Audiomack Top Playlists available</div>';
    }
    return `<section class="home-section home-audiomack-section" id="home-audiomack-playlists"><div class="home-section-title">Top Playlists · Audiomack</div>${content.startsWith('<div class="home-row') ? content : `<div class="home-row">${content}</div>`}</section>`;
}

function openAudiomackCategory(id) {
    globalThis.location.href = `/Categories?provider=audiomack&id=${encodeURIComponent(id || '')}`;
}

function openAppleCategory(path) {
    globalThis.location.href = `/Categories?provider=apple&path=${path}`;
}

async function loadYouTubeHomeSections(requestId) {
    homeYouTubeBrowseStatus = 'loading';
    try {
        const response = await fetch('/api/youtube/browse/sections');
        const data = await response.json();
        if (requestId !== homeLoadRequestSeq) return;
        if (!response.ok || !data.success) throw new Error(data.error || 'YouTube Music unavailable');
        const trending = homeYouTubeSections.filter(section => section.role === 'trending');
        homeYouTubeSections = [...(data.sections || []).filter(section => section.role !== 'trending'), ...trending];
        if (!trending.length) homeYouTubeSections.push(...(data.sections || []).filter(section => section.role === 'trending'));
        homeYouTubeBrowseStatus = 'ready';
    } catch (error) {
        if (requestId !== homeLoadRequestSeq) return;
        // Featured discovery must not discard an already loaded trending chart.
        homeYouTubeSections = homeYouTubeSections.filter(section => section.role === 'trending');
        homeYouTubeBrowseStatus = 'error';
    }
    if (homeLatestSections.length) refreshHomeProviderSections('ytmusic');
}

async function loadYouTubeHomeTrending(requestId) {
    homeYouTubeStatus = 'loading';
    try {
        const response = await fetch('/api/youtube/browse/trending');
        const data = await response.json();
        if (requestId !== homeLoadRequestSeq) return;
        if (!response.ok || !data.success) throw new Error(data.error || 'YouTube Music trending unavailable');
        homeYouTubeSections = [...homeYouTubeSections.filter(section => section.role !== 'trending'), ...(data.sections || [])];
        homeYouTubeStatus = 'ready';
    } catch (error) {
        if (requestId !== homeLoadRequestSeq) return;
        homeYouTubeStatus = 'error';
    }
    if (homeTrendingProvider === 'ytmusic' && homeLatestSections.length) refreshHomeTrendingSection();
}

function renderYouTubeHomeTrending() {
    if (homeYouTubeStatus !== 'ready') return `<div class="empty-section">${homeYouTubeStatus === 'loading' ? 'Loading YouTube Music...' : 'YouTube Music unavailable'}</div>`;
    const section = homeYouTubeSections.find(s => s.role === 'trending');
    return ((section?.items || []).map(item => HomeViewHelpers.renderYouTubeBrowseItem(item, renderHomeTrendingSongItem)).join('') || '<div class="empty-section">No YouTube Music trending chart available</div>');
}

function renderYouTubeFeaturedPlaylists() {
    let content;
    if (homeYouTubeBrowseStatus !== 'ready') {
        content = `<div class="empty-section">${homeYouTubeBrowseStatus === 'loading' ? 'Loading YouTube Music...' : 'YouTube Music unavailable'}</div>`;
    } else {
        const seen = new Set();
        const playlists = homeYouTubeSections.filter(section => section.role !== 'trending' && section.role !== 'videos')
            .flatMap(section => section.items || []).filter(item => {
                const id = String(item.browseId || item.id || '');
                if (item.type !== 'playlist' || !id || seen.has(id)) return false;
                seen.add(id);
                return true;
            });
        content = playlists.length ? renderDeferredHomeRow('home-row', playlists, item => HomeViewHelpers.renderYouTubeBrowseItem(item, renderHomeItem))
            : '<div class="empty-section">No YouTube Music featured playlists available</div>';
    }
    return `<section class="home-section home-youtube-section" id="home-youtube-featured-playlists"><div class="home-section-title">Featured playlists · YouTube Music</div>${content.startsWith('<div class="home-row') ? content : `<div class="home-row">${content}</div>`}</section>`;
}

function renderYouTubeHomeRows() {
    if (homeYouTubeBrowseStatus !== 'ready') return '';
    return homeYouTubeSections.filter(section => section.role !== 'trending' && section.role !== 'videos'
        && String(section.title || '').trim().toLowerCase() !== 'new music videos')
        .map(section => ({ ...section, items: (section.items || []).filter(item => item.type !== 'playlist' && item.type !== 'video' && item.type !== 'browse-category') }))
        .filter(section => section.items.length)
        .map(section => `<section class="home-section home-youtube-section"><div class="home-section-title">${escapeHtml(section.title)} · YouTube Music</div>${renderDeferredHomeRow('home-row', section.items, item => HomeViewHelpers.renderYouTubeBrowseItem(item, renderHomeItem))}</section>`).join('');
}

function openYouTubeCategory(id, parameters) {
    globalThis.location.href = `/Categories?provider=ytmusic&id=${id}&parameters=${parameters}`;
}

async function loadAppleHomeSections(requestId, refreshEnabled = false) {
    if (requestId !== homeLoadRequestSeq) return;
    if (homeAppleRefresh.inFlight?.requestId === requestId) return homeAppleRefresh.inFlight.promise;
    const pending = { requestId, promise: null };
    homeAppleRefresh.inFlight = pending;
    pending.promise = (async () => {
        try {
            const response = await fetch(`/api/apple/browse/sections${refreshEnabled ? '?refresh=1' : ''}`, { cache: 'no-store' });
            if (!response.ok) throw new Error(`Apple Music browse request failed (${response.status})`);
            const data = await response.json();
            if (requestId !== homeLoadRequestSeq) return;
            if (!data.success || !Array.isArray(data.sections)) throw new Error(data.error || 'Apple Music browse unavailable');
            // Defensively reject empty "success" payloads: they must not clear already loaded rows.
            if (!data.sections.some(section => (section?.items || []).length > 0)) throw new Error('Apple Music browse returned no usable sections');
            homeAppleSections = data.sections;
            homeAppleStatus = 'ready';
            homeAppleRefresh.loadedAt = Date.now();
            homeAppleRefresh.retryAt = 0;
        } catch (error) {
            if (requestId !== homeLoadRequestSeq) return;
            homeAppleStatus = homeAppleSections.length ? 'ready' : 'error';
            homeAppleRefresh.retryAt = Date.now() + 30000;
            console.warn('Apple Music home sections unavailable:', error);
        } finally {
            if (homeAppleRefresh.inFlight === pending) {
                homeAppleRefresh.inFlight = null;
                if (requestId === homeLoadRequestSeq) scheduleAppleHomeRefresh();
            }
        }
        if (requestId === homeLoadRequestSeq) {
            // Apple renders as soon as its own data arrives: refresh into the rendered base feed
            // when present, otherwise mount the provider structure without waiting for Deezer.
            if (homeLatestSections.length) refreshHomeProviderSections('apple');
            else mountAppleHomeSectionsWithoutBase();
        }
    })();
    return pending.promise;
}

function scheduleAppleHomeRefresh() {
    clearTimeout(homeAppleRefresh.timer);
    homeAppleRefresh.timer = null;
    if (document.hidden || new URLSearchParams(globalThis.location.search).get('channel')) return;
    homeAppleRefresh.timer = setTimeout(() => {
        void refreshAppleHomeSectionsIfDue();
    }, Math.max(0, nextAppleHomeRefreshAt() - Date.now()));
}

function refreshAppleHomeSectionsIfDue() {
    if (document.hidden || new URLSearchParams(globalThis.location.search).get('channel')) {
        clearTimeout(homeAppleRefresh.timer);
        homeAppleRefresh.timer = null;
        return;
    }
    if (homeAppleRefresh.inFlight?.requestId === homeLoadRequestSeq) return homeAppleRefresh.inFlight.promise;
    if (Date.now() < nextAppleHomeRefreshAt()) {
        scheduleAppleHomeRefresh();
        return;
    }
    // Do not force refresh=1 here: AppleBrowseRefreshHostedService owns server-side
    // freshness, and an ordinary read returns the retained snapshot immediately.
    return loadAppleHomeSections(homeLoadRequestSeq, false);
}

// A failure retry (retryAt) always comes before the next scheduled refresh; without a
// pending retry the ordinary eight-hour deadline applies.
function nextAppleHomeRefreshAt() {
    const retryAt = homeAppleRefresh.retryAt || 0;
    if (retryAt) return retryAt;
    return homeAppleRefresh.loadedAt ? homeAppleRefresh.loadedAt + homeAppleRefresh.intervalMs : 0;
}

function mountAppleHomeSectionsWithoutBase() {
    const container = document.getElementById('home-sections');
    if (!container || new URLSearchParams(globalThis.location.search).get('channel')) return;
    const trendingMarkup = `${renderHomeTrendingHeading('<div class="home-section-title">Trending Songs</div>')}<div class="home-trending-grid">${renderHomeTrendingSectionContent()}</div>`;
    const existingTrending = container.querySelector('#home-trending');
    if (existingTrending) {
        // The provider shell may already be mounted with a loading placeholder: Apple's
        // completion must replace it instead of leaving the placeholder stranded.
        existingTrending.innerHTML = trendingMarkup;
    } else {
        container.insertAdjacentHTML('afterbegin', `<div class="home-section" id="home-trending">${trendingMarkup}</div>`);
    }
    removeHomeProviderSections(container, '.home-apple-section');
    const appleRows = renderAppleHomeRows();
    if (appleRows) container.insertAdjacentHTML('beforeend', appleRows);
    const updated = container.querySelector('[data-apple-role="updated-playlists"]');
    if (updated) container.querySelector('#home-popular-radio')?.after(updated);
    observeHomeDeferredRows(container);
    observeLazyImages(container);
    syncHomeTrendingPlaybackFromSession();
}

function renderEmptyHomeSections(container) {
    if (!container) return;
    if (new URLSearchParams(globalThis.location.search).get('channel')) {
        container.innerHTML = '<div class="empty-section">No home sections available</div>';
        return;
    }
    // A successful empty base feed must keep the root provider structure. Reuse the
    // existing mount helpers, and do not redraw rows that are already on the page.
    const alreadyMounted = !!container.querySelector('#home-trending');
    if (!alreadyMounted) {
        container.innerHTML = '';
        homeTrendingRenderEntry = null;
        mountAppleHomeSectionsWithoutBase();
    } else if (!container.querySelector('.home-apple-section')) {
        const appleRows = renderAppleHomeRows();
        if (appleRows) container.insertAdjacentHTML('beforeend', appleRows);
    }
    if (!container.querySelector('.home-audiomack-section')) {
        const audiomackPlaylists = renderAudiomackTopPlaylists();
        if (audiomackPlaylists) container.insertAdjacentHTML('beforeend', audiomackPlaylists);
    }
    if (!container.querySelector('.home-youtube-section')) {
        const featured = renderYouTubeFeaturedPlaylists();
        const rows = renderYouTubeHomeRows();
        if (featured) container.insertAdjacentHTML('beforeend', featured);
        if (rows) container.insertAdjacentHTML('beforeend', rows);
    }
    observeHomeDeferredRows(container);
    observeLazyImages(container);
    syncHomeTrendingPlaybackFromSession();
}

function renderHomeTrendingSectionContent() {
    if (homeTrendingProvider === 'ytmusic') return renderYouTubeHomeTrending();
    if (homeTrendingProvider === 'audiomack') return renderAudiomackHomeTrending();
    if (homeTrendingProvider === 'apple') return renderAppleHomeTrending();
    const placeholder = `<div class="empty-section">${homeSpotifyStatus === 'loading' ? 'Loading Spotify Trending Songs...' : homeSpotifyStatus === 'error' ? 'Spotify Trending Songs unavailable' : 'No Spotify Trending Songs available'}</div>`;
    if (typeof spotifyHomeSections === 'undefined' || !Array.isArray(spotifyHomeSections) || spotifyHomeSections.length === 0) return placeholder;
    const trending = spotifyHomeSections.find(section =>
        (section?.title || '').toString().trim().toLowerCase() === 'trending songs') || spotifyHomeSections[0];
    const items = Array.isArray(trending?.items)
        ? trending.items
        : spotifyHomeSections.flatMap(section => Array.isArray(section?.items) ? section.items : []);
    return items.map(item => renderHomeTrendingSongItem(item)).join('') || placeholder;
}

function renderHomeTrendingProviders() {
    const appleIconSrc = globalThis.DeezSpoTag?.resolvePlatformIcon?.('applemusic', '/images/icons/applemusic-dark.png') || '/images/icons/applemusic-dark.png';
    return `<div class="home-trending-providers" role="group" aria-label="Trending Songs provider">
        ${['spotify', 'apple', 'ytmusic', 'audiomack'].map(provider => {
            const name = provider === 'apple' ? 'Apple Music' : provider === 'ytmusic' ? 'YouTube Music' : provider === 'audiomack' ? 'Audiomack' : 'Spotify';
            const iconSrc = provider === 'audiomack' ? '/images/availability/audiomack.svg' : provider === 'apple' ? appleIconSrc : `/images/icons/${provider === 'ytmusic' ? 'youtube-music.png' : 'spotify.png'}`;
            const platformIconAttr = provider === 'apple' ? ' data-platform-icon="applemusic"' : '';
            return `<button type="button" class="home-filter-btn" aria-label="${name}" aria-pressed="${homeTrendingProvider === provider}" onclick="selectHomeTrendingProvider('${provider}')"><img src="${iconSrc}"${platformIconAttr} alt="" aria-hidden="true"> <span>${name}</span></button>`;
        }).join('')}
    </div>`;
}

function renderHomeTrendingHeading(titleHtml) {
    return `<div class="home-trending-heading">${titleHtml}${renderHomeTrendingProviders()}</div>`;
}

function selectHomeTrendingProvider(provider) {
    if (provider !== 'spotify' && provider !== 'apple' && provider !== 'ytmusic' && provider !== 'audiomack') return;
    homeTrendingProvider = provider;
    if (provider === 'apple') void refreshAppleHomeSectionsIfDue();
    refreshHomeTrendingSection();
}

function renderAppleHomeTrending() {
    if (homeAppleStatus === 'loading') return '<div class="empty-section">Loading Apple Music Trending Songs...</div>';
    if (homeAppleStatus === 'error') return '<div class="empty-section">Apple Music Trending Songs unavailable</div>';
    const items = homeAppleSections.find(section => section.role === 'trending')?.items || [];
    return items.map(HomeViewHelpers.renderAppleBrowseItem).join('') || '<div class="empty-section">No Apple Music Trending Songs available</div>';
}

function renderAppleHomeRows() {
    if (homeAppleStatus !== 'ready') {
        return `<section class="home-section home-apple-section"><div class="empty-section">${homeAppleStatus === 'error' ? 'Apple Music browse unavailable' : 'Loading Apple Music browse...'}</div></section>`;
    }
    return ['new-this-week', 'recent-releases', 'updated-playlists', 'videos'].map(role => {
        const section = homeAppleSections.find(entry => entry.role === role);
        if (!section?.items?.length) return '';
        const video = role === 'videos';
        return `<section class="home-section home-apple-section" data-apple-role="${role}">
            <div class="home-section-title">${escapeHtml(section.title)} <span class="home-apple-provider">Apple Music</span></div>
            ${renderDeferredHomeRow(video ? 'home-apple-videos' : 'home-row', section.items, video ? HomeViewHelpers.renderAppleBrowseItem : renderHomeItem)}
        </section>`;
    }).join('');
}

function renderDeferredHomeRow(rowClass, items, renderItem) {
    const key = String(++homeDeferredRowSeq);
    homeDeferredRowRenders.set(key, () => items.map(renderItem).join(''));
    return `<div class="${rowClass}" data-home-deferred-row="${key}" data-home-row-count="${items.length}" style="min-height:240px"></div>`;
}

function hydrateHomeDeferredRow(row) {
    const key = row.dataset.homeDeferredRow;
    const render = homeDeferredRowRenders.get(key);
    if (!render) return;
    homeDeferredRowRenders.delete(key);
    homeDeferredRowObserver?.unobserve(row);
    row.innerHTML = render();
    row.style.minHeight = '';
    delete row.dataset.homeDeferredRow;
    observeLazyImages(row);
    syncHomeTrendingPlaybackFromSession();
}

function observeHomeDeferredRows(container) {
    if (!container) return;
    if (!homeDeferredRowObserver) homeDeferredRowObserver = new IntersectionObserver(entries => {
        entries.filter(entry => entry.isIntersecting).forEach(entry => hydrateHomeDeferredRow(entry.target));
    }, { rootMargin: '400px' });
    container.querySelectorAll('[data-home-deferred-row]').forEach(row => {
        const cardSize = Number.parseFloat(getComputedStyle(row).getPropertyValue('--art-card-size')) || 200;
        const columns = Math.max(1, Math.floor((row.clientWidth + 16) / (cardSize + 16)));
        row.style.minHeight = `${Math.ceil(Number(row.dataset.homeRowCount) / columns) * (cardSize + 84)}px`;
        homeDeferredRowObserver.observe(row);
    });
}

function removeHomeProviderSections(container, selector) {
    container.querySelectorAll(selector).forEach(section => {
        section.querySelectorAll('[data-home-deferred-row]').forEach(row => {
            homeDeferredRowRenders.delete(row.dataset.homeDeferredRow);
            homeDeferredRowObserver?.unobserve(row);
        });
        section.querySelectorAll('[data-lazy-bg]').forEach(image => lazyImageObserver.unobserve(image));
        section.remove();
    });
}

function refreshHomeProviderSections(provider) {
    const container = document.getElementById('home-sections');
    if (!container) return;
    if (provider === 'audiomack') {
        removeHomeProviderSections(container, '.home-audiomack-section');
        container.querySelector('#home-categories')?.insertAdjacentHTML('afterend', renderAudiomackTopPlaylists());
    } else if (provider === 'ytmusic') {
        removeHomeProviderSections(container, '.home-youtube-section');
        container.querySelector('#home-categories')?.insertAdjacentHTML('afterend', renderYouTubeFeaturedPlaylists());
        const appleRows = container.querySelector('.home-apple-section:not([data-apple-role="updated-playlists"])');
        if (appleRows) appleRows.insertAdjacentHTML('beforebegin', renderYouTubeHomeRows());
        else container.insertAdjacentHTML('beforeend', renderYouTubeHomeRows());
    } else {
        removeHomeProviderSections(container, '.home-apple-section');
        container.insertAdjacentHTML('beforeend', renderAppleHomeRows());
        const updated = container.querySelector('[data-apple-role="updated-playlists"]');
        if (updated) container.querySelector('#home-popular-radio')?.after(updated);
    }
    observeHomeDeferredRows(container);
    observeLazyImages(container);
    if (homeTrendingProvider === provider) refreshHomeTrendingSection();
}

function refreshHomeTrendingSection() {
    const section = document.getElementById('home-trending');
    if (!section) return;
    const previousWatchKey = section.querySelector('[data-home-trending-tracklist]')?.dataset.homeTrendingTracklist;
    if (previousWatchKey) homeTrendingWatchMetaCache.delete(previousWatchKey);
    if (homeTrendingRenderEntry) {
        section.outerHTML = renderHomeSectionEntry(homeTrendingRenderEntry.entry, homeTrendingRenderEntry.index, false);
    } else {
        const items = homeTrendingProvider === 'ytmusic' ? renderYouTubeHomeTrending() : homeTrendingProvider === 'audiomack' ? renderAudiomackHomeTrending() : homeTrendingProvider === 'apple' ? renderAppleHomeTrending()
            : (typeof spotifyHomeSections !== 'undefined' && Array.isArray(spotifyHomeSections) && spotifyHomeSections.length
                ? ((spotifyHomeSections.find(section => (section?.title || '').toString().trim().toLowerCase() === 'trending songs') || spotifyHomeSections[0]).items || [])
                    .map(item => renderHomeTrendingSongItem(item)).join('')
                : `<div class="empty-section">${homeSpotifyStatus === 'loading' ? 'Loading Spotify Trending Songs...' : 'Spotify Trending Songs unavailable'}</div>`);
        section.innerHTML = `${renderHomeTrendingHeading('<div class="home-section-title">Trending Songs</div>')}<div class="home-trending-grid">${items}</div>`;
    }
    const updated = document.getElementById('home-trending');
    observeLazyImages(updated);
    syncHomeTrendingPlaybackFromSession();
    if (homeTrendingProvider === 'spotify') scheduleHomeTrendingTrackMappingWarmup();
    if (homeTrendingProvider === 'audiomack') primeAudiomackTrendingTrackMappings();
}

async function fetchSpotifyHomeJson(path) {
    const response = await fetch(path, { cache: 'no-store' });
    if (!response.ok) {
        throw new Error(`HTTP error! status: ${response.status}`);
    }
    return response.json();
}

function mapSpotifyHomeCategories(categories) {
    if (!Array.isArray(categories)) {
        return [];
    }

    return categories.map((category) => {
        const id = String(category?.id || '').trim();
        const name = String(category?.name || category?.title || '').trim();
        if (!id || !name) {
            return null;
        }
        return {
            source: 'spotify',
            type: 'category',
            id,
            categoryId: id,
            uri: category?.uri || `spotify:genre:${id}`,
            title: name,
            name,
            coverUrl: category?.image_url || category?.imageUrl || category?.coverUrl || '',
            background_color: category?.background_color || category?.backgroundColor || ''
        };
    }).filter(Boolean);
}

function fetchSpotifyHomeEnhancements(refreshEnabled) {
    const sectionsUrl = new URL('/api/spotify/home-feed/sections', globalThis.location.origin);
    sectionsUrl.searchParams.set('timeZone', getBrowserTimeZone());
    const browseUrl = new URL('/api/spotify/home-feed/browse', globalThis.location.origin);
    if (refreshEnabled) {
        // Explicit refresh must revalidate both the personalized sections and the category catalog.
        sectionsUrl.searchParams.set('refresh', 'true');
        browseUrl.searchParams.set('refresh', 'true');
    }

    const sectionsPromise = fetchSpotifyHomeJson(sectionsUrl.toString());
    const categoriesPromise = fetchSpotifyHomeJson(browseUrl.toString());
    return {
        sections: sectionsPromise,
        categories: categoriesPromise,
        // Combined settlement is exposed for callers that need completion notification, but
        // section and category rendering never wait on each other.
        settled: Promise.allSettled([sectionsPromise, categoriesPromise])
    };
}

async function settleHomeEnhancement(promise) {
    if (!promise) {
        return { status: 'rejected', reason: new Error('Spotify enhancement unavailable') };
    }
    try {
        return { status: 'fulfilled', value: await promise };
    } catch (reason) {
        return { status: 'rejected', reason };
    }
}

async function applySpotifyHomeEnhancements(pending, baseSections, requestId) {
    if (!pending) {
        return;
    }

    // Categories own their own completion: start them before awaiting sections so a stalled
    // sections response cannot delay a ready catalog. Both paths independently guard on
    // homeLoadRequestSeq, and neither touches the other's rendered rows.
    void applySpotifyHomeCategories(pending.categories, requestId);

    // Sections render as soon as their own response is available. A slow or failed catalog
    // request must never hold the songs behind a loading placeholder.
    const sectionsResult = await settleHomeEnhancement(pending.sections);
    if (requestId !== homeLoadRequestSeq) {
        return;
    }

    if (sectionsResult.status === 'rejected') {
        console.warn('Spotify Home sections could not be loaded:', sectionsResult.reason);
    }
    const spotifySections = sectionsResult.status === 'fulfilled' && Array.isArray(sectionsResult.value?.sections)
        ? sectionsResult.value.sections
        : [];
    if (sectionsResult.status === 'fulfilled' && sectionsResult.value?.accountKey) {
        homeSpotifyAccountKey = String(sectionsResult.value.accountKey);
    }
    if (spotifySections.length > 0) {
        spotifyHomeSections = spotifySections;
        homeSpotifyStatus = 'ready';
        // Merge against the live base snapshot: the base response may have arrived while the
        // sections request was in flight. The snapshot argument is only a cold-start fallback.
        const liveBase = typeof homeBaseSections !== 'undefined' && Array.isArray(homeBaseSections) ? homeBaseSections : [];
        const baseForMerge = liveBase.length ? liveBase : (Array.isArray(baseSections) ? baseSections : []);
        renderHomeSectionsWithLazyImages(mergeSpotifySectionsIntoHomeSections(baseForMerge, spotifySections));
    } else if (typeof spotifyHomeSections === 'undefined' || !spotifyHomeSections.length) {
        // No usable content and no previous success: report the failure accurately.
        homeSpotifyStatus = 'error';
    }
}

async function applySpotifyHomeCategories(pending, requestId) {
    const result = await settleHomeEnhancement(pending);
    if (requestId !== homeLoadRequestSeq) {
        return;
    }

    if (result.status === 'rejected') {
        console.warn('Spotify Home categories could not be loaded:', result.reason);
        homeCategoryStatus.spotify = 'error';
        // Keep the previously loaded categories and every successful song row untouched.
        refreshHomeCategories();
        return;
    }

    if (result.value?.accountKey) {
        homeSpotifyAccountKey = String(result.value.accountKey);
    }
    spotifyHomeCategories = mapSpotifyHomeCategories(result.value?.categories);
    homeCategoryStatus.spotify = spotifyHomeCategories.length ? 'ready' : 'error';
    refreshHomeCategories();
}

function mergeSpotifySupplementalSections(payload) {
    const accountKey = String(payload?.accountKey || '');
    if (!accountKey || !homeSpotifyAccountKey || accountKey !== homeSpotifyAccountKey) {
        return false;
    }
    const stamp = Number(payload?.fetchedAt || 0);
    if (stamp && stamp < homeSpotifyFeedStamp) {
        return false;
    }
    const incoming = Array.isArray(payload?.sections) ? payload.sections : [];
    if (!incoming.length) {
        return false;
    }

    const merged = incoming.slice();
    const seen = new Set(merged.map(section => String(section?.title || '').trim().toLowerCase()));
    for (const section of homeLatestSections) {
        const title = String(section?.title || '').trim().toLowerCase();
        if (title && !seen.has(title)) {
            seen.add(title);
            merged.push(section);
        }
    }
    if (!merged.length) {
        return false;
    }

    homeSpotifyFeedStamp = stamp || homeSpotifyFeedStamp;
    // Reuse the existing renderer: it preserves the selected provider and restores playback
    // state through syncHomeTrendingPlaybackFromSession.
    renderHomeSectionsWithLazyImages(merged);
    return true;
}

function dedupeExactHomeArtistItems(items, helpers) {
    const seenExact = new Map();
    const stableItems = [];
    for (const item of items) {
        if (!item || typeof item !== 'object') {
            continue;
        }

        const source = helpers.getItemSource(item);
        const type = helpers.getItemType(item);
        const id = helpers.getItemId(item);
        if (source && type && id) {
            const key = `${source}:${type}:${id}`;
            if (seenExact.has(key)) {
                const existingIndex = seenExact.get(key);
                const existingItem = stableItems[existingIndex];
                if (helpers.isArtistItem(existingItem) && helpers.isArtistItem(item)) {
                    stableItems[existingIndex] = helpers.choosePreferredArtistCard(existingItem, item);
                }
                continue;
            }
            seenExact.set(key, stableItems.length);
        }
        stableItems.push(item);
    }

    return stableItems;
}

function dedupeCrossSourceHomeArtistItems(items, helpers) {
    const firstArtistByName = new Map();
    const deduped = [];
    for (const item of items) {
        if (!helpers.isArtistItem(item)) {
            deduped.push(item);
            continue;
        }

        const nameKey = helpers.normalizeArtistNameKey(helpers.getArtistDisplayName(item));
        if (!nameKey) {
            deduped.push(item);
            continue;
        }

        if (!firstArtistByName.has(nameKey)) {
            firstArtistByName.set(nameKey, deduped.length);
            deduped.push(item);
            continue;
        }

        const existingIndex = firstArtistByName.get(nameKey);
        const existingItem = deduped[existingIndex];
        if (!helpers.isSameCrossSourceArtist(existingItem, item)) {
            deduped.push(item);
            continue;
        }

        deduped[existingIndex] = helpers.choosePreferredArtistCard(existingItem, item);
    }

    return deduped;
}

function dedupeMergedHomePopularArtistItems(items, helpers) {
    if (!Array.isArray(items) || items.length === 0) {
        return [];
    }
    return dedupeCrossSourceHomeArtistItems(dedupeExactHomeArtistItems(items, helpers), helpers);
}

function resolveHomeSectionRowClass(layoutRaw, isDiscover, isTrendingSongs, isTopGenres, isChannelSection) {
    if (isDiscover) {
        return 'discover-grid';
    }
    if (isTrendingSongs) {
        return 'home-trending-grid';
    }
    if (isTopGenres || isChannelSection) {
        return 'top-genres-grid';
    }
    return layoutRaw === 'grid' ? 'home-grid' : 'home-row';
}

function resolveHomeSectionLimit(section, options) {
    const hasSectionItems = Array.isArray(section?.items) && section.items.length > 0;
    const preserveAllItems = section?.__preserveAllItems === true || section?.preserveAllItems === true;
    if (preserveAllItems && hasSectionItems) {
        return section.items.length;
    }
    if (options.isChannelPage) {
        return 60;
    }
    if (options.isTrendingSongs) {
        return 20;
    }
    return options.maxItemsPerSection;
}

function filterHomeSectionItems(items, options) {
    if (options.isDiscover || options.isTopGenres || options.isTrendingSongs) {
        return items;
    }
    return items.filter(item => !options.isGhostHomeItem(item));
}

function applyPopularRadioPreviewItems(items, options) {
    if (options.isChannelPage || !options.isPopularRadio || items.length <= options.popularRadioPreviewCount) {
        return items;
    }
    return [
        ...items.slice(0, options.popularRadioPreviewCount),
        { __homeAction: 'popular-radio-see-more' }
    ];
}

function computeHomeSectionRenderMeta(section, options) {
    const normalizedTitle = options.normalizeTitle(section?.title);
    const isTrendingSongs = normalizedTitle === 'trending songs';
    const isPopularRadio = options.isPopularRadioSection(section);
    const sectionLimit = resolveHomeSectionLimit(section, {
        isChannelPage: options.isChannelPage,
        isTrendingSongs,
        maxItemsPerSection: options.maxItemsPerSection
    });
    const items = Array.isArray(section?.items) ? section.items.slice(0, sectionLimit) : [];
    const layoutRaw = (section?.layout || '').toString().toLowerCase();
    const filter = section?.filter || null;
    const hasFilter = layoutRaw === 'filterable-grid' && Array.isArray(filter?.options) && filter.options.length > 0;
    const isDiscover = normalizedTitle === 'discover';
    const isTopGenres = normalizedTitle === 'your top genres' || normalizedTitle === 'categories';
    const isChannelSection = items.length > 0 && items.every(item => (item?.type || '').toString().toLowerCase() === 'channel');
    const rowClass = resolveHomeSectionRowClass(layoutRaw, isDiscover, isTrendingSongs, isTopGenres, isChannelSection);
    const filteredItems = applyPopularRadioPreviewItems(
        filterHomeSectionItems(items, {
            isDiscover,
            isTopGenres,
            isTrendingSongs,
            isGhostHomeItem: options.isGhostHomeItem
        }),
        {
            isChannelPage: options.isChannelPage,
            isPopularRadio,
            popularRadioPreviewCount: options.popularRadioPreviewCount
        }
    );
    const isSpaceAware = filteredItems.length > 0
        && filteredItems.length < options.spaceAwareThreshold
        && rowClass !== 'discover-grid';

    return {
        normalizedTitle,
        isTrendingSongs,
        isPopularRadio,
        layoutRaw,
        filter,
        hasFilter,
        isDiscover,
        isTopGenres,
        rowClass,
        items,
        filteredItems,
        isSpaceAware
    };
}

function renderHomeSectionCardItem(item, meta) {
    if (item?.__homeAction === 'popular-radio-see-more') {
        return renderPopularRadioSeeMoreCard();
    }
    if (!meta.hasFilter) {
        if (meta.isDiscover) {
            return renderDiscoveryItem(item);
        }
        if (meta.isTopGenres) {
            return renderTopGenresItem(item);
        }
        return renderHomeItem(item);
    }

    const filterIds = (item?.filter_option_ids || []).map(String);
    const dataAttr = filterIds.length ? ` data-filter-ids="${filterIds.join(',')}"` : '';
    let rendered = renderHomeItem(item);
    if (meta.isDiscover) {
        rendered = renderDiscoveryItem(item);
    } else if (meta.isTopGenres) {
        rendered = renderTopGenresItem(item);
    }
    return `<div class="home-filtered-item"${dataAttr}>${rendered}</div>`;
}

function homeCategoryKey(item) {
    const title = String(item.title || item.name || '').normalize('NFKD').replace(/[\u0300-\u036f]/g, '').toLowerCase();
    const key = title.replace(/[^a-z0-9]/g, '');
    const aliases = { hiphoprap: 'hiphop', african: 'afro', afrobeats: 'afro', madeforyou: 'foryou', liveevents: 'concerts', rbsoul: 'rb', randb: 'rb', randbsoul: 'rb', christianandgospel: 'christian', christiangospel: 'christian', gospel: 'christian', danceelectronic: 'dance', danceandelectronic: 'dance', indiealternative: 'alternative', indieandalternative: 'alternative' };
    return aliases[key] || key;
}

function selectHomeCategoryRows(deezerItems) {
    const seen = new Set();
    const take = (items, count) => items.filter(item => {
        const key = homeCategoryKey(item);
        if (!key || seen.has(key)) return false;
        if (count <= 0) return false;
        seen.add(key); count--; return true;
    });
    const deezer = take(deezerItems.filter(item => homeCategoryKey(item) !== 'spatialaudio'), 5);
    const spotify = take(spotifyHomeCategories.filter(item => homeCategoryKey(item) !== 'spatialaudio' && !/podcast/i.test(item.title || item.name || '')), 5);
    const appleCandidates = homeAppleCategories.filter(item => item.type === 'browse-category' && !/video/i.test(`${item.title || item.name || ''} ${item.target || ''}`));
    const spatial = appleCandidates.find(item => homeCategoryKey(item) === 'spatialaudio');
    const apple = take(spatial ? [spatial, ...appleCandidates.filter(item => item !== spatial)] : appleCandidates, 5);
    const youtube = take(homeYouTubeCategories.filter(item => item.type === 'browse-category'), 4);
    // Audiomack gets its own row (YouTube Music stays last): dedupe within the
    // Audiomack catalog only, so shared genre names on earlier rows cannot
    // starve this row of cards.
    const audiomackSeen = new Set();
    const audiomack = homeAudiomackCategories
        .filter(item => item.type === 'browse-hub')
        .filter(item => {
            const key = homeCategoryKey(item);
            if (!key || audiomackSeen.has(key)) return false;
            audiomackSeen.add(key);
            return true;
        })
        .slice(0, 5);
    return [{ source: 'deezer', items: deezer }, { source: 'spotify', items: spotify }, { source: 'apple', items: apple }, { source: 'audiomack', items: audiomack }, { source: 'ytmusic', items: youtube }];
}

function renderHomeCategoryRows(deezerItems) {
    const labels = { deezer: 'Deezer', spotify: 'Spotify', apple: 'Apple Music', ytmusic: 'YouTube Music', audiomack: 'Audiomack' };
    return selectHomeCategoryRows(deezerItems).map(({ source, items }) => {
        const count = source === 'ytmusic' ? 4 : 5;
        const status = source === 'spotify' ? (homeCategoryStatus.spotify || homeSpotifyStatus) : homeCategoryStatus[source];
        let cards = items.map(item => renderTopGenresItem(item)).join('');
        for (let index = items.length; index < count; index++) {
            cards += `<div class="top-genres-card top-genres-card--more home-category-status">${status === 'loading' ? `Loading ${labels[source]}…` : `${labels[source]} category unavailable`}</div>`;
        }
        if (source === 'ytmusic') cards += '<a class="top-genres-card top-genres-card--more" href="/Categories">Show more</a>';
        return `<div class="home-category-provider-row" data-category-provider="${source}" aria-label="${labels[source]} categories">${cards}</div>`;
    }).join('');
}

function renderHomeTopGenresCards(meta, isChannelPage) {
    const baseTopGenresItems = meta.items;
    return {
        cards: isChannelPage ? mergeSpotifyCategories(baseTopGenresItems, baseTopGenresItems.length).map(item => renderTopGenresItem(item)).join('') : renderHomeCategoryRows(baseTopGenresItems),
        deezerItemsAttr: `data-deezer-items="${encodeURIComponent(JSON.stringify(baseTopGenresItems))}"`
    };
}

function resolveHomeSectionRowSpaceAwareMin(rowClass) {
    if (rowClass === 'home-grid') {
        return 'var(--art-grid-min)';
    }
    if (rowClass === 'home-row') {
        return 'var(--art-card-size)';
    }
    return '0px';
}

function renderHomeSectionEntry(entry, index, isChannelPage) {
    const section = entry.section;
    const meta = entry.meta;
    const filterId = `home-filter-${index}`;
    const filtersHtml = meta.hasFilter
        ? `<div class="home-filters" data-filter-group="${filterId}">
            ${meta.filter.options.map(opt => `<button class="home-filter-btn" data-filter-id="${escapeHtml(opt.id)}">${escapeHtml(opt.label || opt.id)}</button>`).join('')}
           </div>`
        : '';
    const showMore = !meta.isPopularRadio && section.hasMore && section.pagePath
        ? `<div class="home-section-more"><button class="action-btn action-btn-sm" data-home-channel="${escapeHtml(section.pagePath)}">Show more</button></div>`
        : '';
    const sectionIdAttr = meta.isTrendingSongs ? ' id="home-trending"' : meta.isPopularRadio && !isChannelPage ? ' id="home-popular-radio"' : meta.isTopGenres && !isChannelPage ? ' id="home-categories"' : '';
    const trendingWatchKey = meta.isTrendingSongs && (isChannelPage || homeTrendingProvider === 'spotify')
        ? cacheHomeTrendingWatchMeta(section, meta.filteredItems)
        : '';
    const titleHtml = trendingWatchKey
        ? `<button type="button" class="home-section-title home-section-title--action" data-home-trending-tracklist="${trendingWatchKey}">${escapeHtml(section.title || '')}</button>`
        : meta.isTrendingSongs
            ? `<a class="home-section-title home-section-title--action" href="/Tracklist?id=home-trending-songs&type=playlist&source=${encodeURIComponent(homeTrendingProvider)}">${escapeHtml(section.title || '')}</a>`
            : `<div class="home-section-title">${escapeHtml(section.title || '')}</div>`;
    const topGenres = meta.isTopGenres ? renderHomeTopGenresCards(isChannelPage ? meta : { ...meta, items: section.items || [] }, isChannelPage) : null;
    let sectionItemsHtml = meta.isTrendingSongs ? '' : meta.filteredItems.map(item => renderHomeSectionCardItem(item, meta)).join('');
    if (meta.isTopGenres && topGenres) {
        sectionItemsHtml = topGenres.cards;
    } else if (meta.isTrendingSongs) {
        sectionItemsHtml = !isChannelPage && homeTrendingProvider !== 'spotify'
            ? (homeTrendingProvider === 'ytmusic' ? renderYouTubeHomeTrending() : homeTrendingProvider === 'audiomack' ? renderAudiomackHomeTrending() : renderAppleHomeTrending())
            : meta.filteredItems.map(item => renderHomeTrendingSongItem(item)).join('');
    }
    const isSpaceAware = meta.isSpaceAware && (isChannelPage || !meta.isTrendingSongs || homeTrendingProvider === 'spotify');
    const rowClass = meta.isTopGenres && !isChannelPage ? 'home-category-rows' : isSpaceAware ? `${meta.rowClass} home-space-aware-row` : meta.rowClass;
    const rowStyle = isSpaceAware
        ? `style="--home-space-aware-count:${meta.filteredItems.length}; --home-space-aware-min:${resolveHomeSectionRowSpaceAwareMin(meta.rowClass)};"`
        : '';
    const deezerItemsAttr = topGenres ? topGenres.deezerItemsAttr : '';

    return `
        <div class="home-section"${sectionIdAttr}>
            ${meta.isTrendingSongs && !isChannelPage ? renderHomeTrendingHeading(titleHtml) : titleHtml}
            ${filtersHtml}
            <div class="${rowClass}" ${rowStyle} ${deezerItemsAttr}>
                ${sectionItemsHtml}
            </div>
            ${meta.isTopGenres ? '' : showMore}
        </div>
    `;
}

function filterHomeSectionsForRender(sections, options) {
    return sections.filter(section => {
        if (options.isEpisodesYouMightLikeSection(section)) return false;
        if (!options.isRecentlyPlayedSection(section)) return true;
        const itemCount = Array.isArray(section?.items) ? section.items.length : 0;
        return itemCount >= 4;
    });
}

function normalizeHomeCategoriesSection(sections, normalizeTitle) {
    const categoriesSection = sections.find(section => normalizeTitle(section?.title) === 'categories');
    const topGenresSection = sections.find(section => normalizeTitle(section?.title) === 'your top genres');
    if (categoriesSection) {
        const alias = { ...categoriesSection, title: 'Categories', __aliasTopGenres: true };
        const trimmed = sections.filter(section => {
            const normalized = normalizeTitle(section?.title);
            return normalized !== 'your top genres' && normalized !== 'categories' && section !== categoriesSection;
        });
        const insertIndex = sections.findIndex(section => normalizeTitle(section?.title) === 'your top genres');
        if (insertIndex >= 0 && insertIndex <= trimmed.length) {
            trimmed.splice(insertIndex, 0, alias);
        } else {
            const categoriesIndex = sections.indexOf(categoriesSection);
            const targetIndex = categoriesIndex >= 0 && categoriesIndex <= trimmed.length ? categoriesIndex : trimmed.length;
            trimmed.splice(targetIndex, 0, alias);
        }
        return trimmed;
    }

    if (topGenresSection) {
        topGenresSection.title = 'Categories';
    }
    return sections;
}

function mergeHomeContinuePopularArtistsSections(sections, options) {
    const continueStreamingIndex = sections.findIndex(section => options.isContinueStreamingSection(section));
    const popularArtistsIndex = sections.findIndex(section => options.isPopularArtistsSection(section));
    if (continueStreamingIndex < 0) {
        return sections;
    }

    const continueSection = sections[continueStreamingIndex] || {};
    const continueArtistItems = options.extractArtistItems(continueSection);
    const hasExplicitPopularArtistsSection = popularArtistsIndex >= 0 && popularArtistsIndex !== continueStreamingIndex;
    const popularArtistsSection = hasExplicitPopularArtistsSection ? (sections[popularArtistsIndex] || {}) : null;
    const spotifyArtistItems = hasExplicitPopularArtistsSection
        ? options.extractArtistItems(popularArtistsSection)
        : options.collectSpotifyArtistItemsForContinueMerge(sections, new Set([continueStreamingIndex]));
    if (continueArtistItems.length === 0 && spotifyArtistItems.length === 0) {
        return sections;
    }

    const mergedArtistItems = options.dedupeMergedPopularArtistItems([
        ...continueArtistItems,
        ...spotifyArtistItems
    ]);
    const mergedSectionSource = popularArtistsSection || continueSection;
    const mergedSection = {
        ...mergedSectionSource,
        title: 'Continue Streaming Popular Artists',
        __preserveAllItems: true,
        items: mergedArtistItems,
        hasMore: (popularArtistsSection?.hasMore === true) || (continueSection.hasMore === true),
        pagePath: (popularArtistsSection?.pagePath || continueSection.pagePath || ''),
        related: popularArtistsSection?.related || continueSection.related || null,
        filter: popularArtistsSection?.filter || continueSection.filter || null,
        layout: popularArtistsSection?.layout || continueSection.layout || 'row'
    };

    if (!hasExplicitPopularArtistsSection) {
        const next = sections.slice();
        next[continueStreamingIndex] = mergedSection;
        return next;
    }

    const compactSections = sections.filter((_, index) => index !== continueStreamingIndex && index !== popularArtistsIndex);
    const mergedInsertIndex = popularArtistsIndex - (continueStreamingIndex < popularArtistsIndex ? 1 : 0);
    compactSections.splice(Math.max(0, mergedInsertIndex), 0, mergedSection);
    return compactSections;
}

function mergeHomeRecommendedNewReleaseSections(sections, options) {
    const recommendedIndexes = sections
        .map((section, index) => options.isRecommendedForTodaySection(section) ? index : -1)
        .filter(index => index >= 0);
    const newReleaseIndexes = sections
        .map((section, index) => options.isNewReleasesForYouSection(section) ? index : -1)
        .filter(index => index >= 0);
    if (recommendedIndexes.length === 0 || newReleaseIndexes.length === 0) {
        return sections;
    }

    const mergeIndexes = new Set([...recommendedIndexes, ...newReleaseIndexes]);
    const mergeSections = [...mergeIndexes]
        .sort((left, right) => left - right)
        .map(index => sections[index])
        .filter(Boolean);
    const preferredBaseSection = mergeSections.find(section => options.isSpotifyHomeSection(section))
        || mergeSections[0]
        || {};
    const mergedItems = options.dedupeSectionItems(
        mergeSections.flatMap(section => Array.isArray(section?.items) ? section.items : [])
    );
    const mergedSection = {
        ...preferredBaseSection,
        title: 'Recommended new releases for you today',
        __preserveAllItems: true,
        items: mergedItems,
        hasMore: mergeSections.some(section => section?.hasMore === true),
        pagePath: mergeSections
            .map(section => (section?.pagePath || '').toString().trim())
            .find(value => value.length > 0) || '',
        related: mergeSections.map(section => section?.related).find(Boolean) || null,
        filter: mergeSections.map(section => section?.filter).find(Boolean) || null,
        layout: mergeSections
            .map(section => (section?.layout || '').toString().trim())
            .find(value => value.length > 0) || 'row'
    };
    const compactSections = sections.filter((_, index) => !mergeIndexes.has(index));
    const popularRadioIndex = compactSections.findIndex(section => options.isPopularRadioSection(section));
    const fallbackInsertIndex = Math.min(...mergeIndexes);
    const insertIndex = popularRadioIndex >= 0
        ? popularRadioIndex + 1
        : Math.min(fallbackInsertIndex, compactSections.length);
    compactSections.splice(insertIndex, 0, mergedSection);
    return compactSections;
}

function repositionHomeCategoriesAfterRecommended(sections, options) {
    const recommendedNewReleasesIndex = sections.findIndex(section => options.isRecommendedNewReleasesCombinedSection(section));
    const categoriesIndex = sections.findIndex(section => options.normalizeTitle(section?.title) === 'categories');
    if (recommendedNewReleasesIndex < 0 || categoriesIndex < 0) {
        return sections;
    }

    const next = sections.slice();
    const [categoriesSection] = next.splice(categoriesIndex, 1);
    const refreshedRecommendedIndex = next.findIndex(section => options.isRecommendedNewReleasesCombinedSection(section));
    const refreshedPopularRadioIndex = next.findIndex(section => options.isPopularRadioSection(section));
    let insertAfterRecommendedIndex = next.length;
    if (refreshedRecommendedIndex >= 0) {
        if (refreshedPopularRadioIndex > refreshedRecommendedIndex) {
            insertAfterRecommendedIndex = refreshedPopularRadioIndex + 1;
        } else {
            insertAfterRecommendedIndex = refreshedRecommendedIndex + 1;
        }
    }
    next.splice(insertAfterRecommendedIndex, 0, categoriesSection);
    return next;
}

function preprocessHomeSectionsForRender(sections, options) {
    let next = filterHomeSectionsForRender(sections, options);
    if (options.isChannelPage) {
        return next;
    }

    next = normalizeHomeCategoriesSection(next, options.normalizeTitle);
    next = mergeHomeContinuePopularArtistsSections(next, options);
    next = mergeHomeRecommendedNewReleaseSections(next, options);
    next = repositionHomeCategoriesAfterRecommended(next, options);
    return next;
}

function orderHomeSectionsForRender(sections, options) {
    if (options.isChannelPage) {
        return sections;
    }

    const normalizedSections = sections.slice();
    const pinned = [];
    const used = new Set();
    const pushPinned = (predicate) => {
        const index = normalizedSections.findIndex((section, sectionIndex) => !used.has(sectionIndex) && predicate(section));
        if (index >= 0) {
            used.add(index);
            pinned.push(normalizedSections[index]);
        }
    };

    pushPinned(section => options.isSpotifyHomeSection(section) && options.normalizeSectionTitle(section?.title) === 'trending songs');
    pushPinned(section => options.isSpotifyHomeSection(section) && options.isMadeForYouSection(section));
    pushPinned(section => options.normalizeSectionTitle(section?.title) === 'discover');
    pushPinned(section => options.isPopularRadioSection(section));
    pushPinned(section => options.normalizeSectionTitle(section?.title) === 'updated playlists');
    pushPinned(section => options.isRecommendedNewReleasesCombinedSection(section));
    pushPinned(section => options.normalizeTitle(section?.title) === 'categories' || options.normalizeTitle(section?.title) === 'your top genres');

    const remaining = normalizedSections.filter((_, index) => !used.has(index));
    return [...pinned, ...remaining];
}

function buildHomeSectionsToRender(orderedSections, computeSectionRenderMeta, isSingleCardNewReleaseSection) {
    return orderedSections
        .map(section => ({ section, meta: computeSectionRenderMeta(section) }))
        .filter(entry => {
            const itemCount = entry.meta.filteredItems.length;
            if (itemCount >= 4) {
                return true;
            }
            return itemCount >= 1 && isSingleCardNewReleaseSection(entry.meta.normalizedTitle);
        });
}

function renderHomeSections(sections) {
    const container = document.getElementById('home-sections');
    if (!sections || sections.length === 0) {
        renderEmptyHomeSections(container);
        return;
    }

    const urlParams = new URLSearchParams(globalThis.location.search);
    const isChannelPage = !!urlParams.get('channel');
    const maxItemsPerSection = isChannelPage ? 60 : 16;
    const popularRadioPreviewCount = 13;
    const normalizeTitle = (value) => (value || '').toString().trim().toLowerCase();
    const normalizeSectionTitle = (value) => normalizeTitle(value).replaceAll(/\s+/g, ' ');
    const isContinueStreamingSection = (section) => {
        const title = normalizeSectionTitle(section?.title);
        return title === 'continue streaming' || title === 'continue listening';
    };
    const isPopularArtistsSection = (section) => {
        const title = normalizeSectionTitle(section?.title);
        return title === 'popular artists' || title === 'popular artist';
    };
    const getSectionItems = (section) => Array.isArray(section?.items) ? section.items : [];
    const extractArtistItems = (section) => getSectionItems(section).filter(isArtistItem);
    const collectSpotifyArtistItemsForContinueMerge = (allSections, skipIndexes = new Set()) => {
        const artists = [];
        if (!Array.isArray(allSections) || allSections.length === 0) {
            return artists;
        }

        for (let index = 0; index < allSections.length; index++) {
            if (skipIndexes.has(index)) {
                continue;
            }
            const section = allSections[index];
            if (!isSpotifyHomeSection(section)) {
                continue;
            }
            const sectionArtists = extractArtistItems(section);
            if (sectionArtists.length === 0) {
                continue;
            }
            artists.push(...sectionArtists);
        }

        return artists;
    };
    const isRecommendedForTodaySection = (section) => {
        return normalizeSectionTitle(section?.title) === 'recommended for today';
    };
    const isNewReleasesForYouSection = (section) => {
        return normalizeSectionTitle(section?.title) === 'new releases for you';
    };
    const isRecommendedNewReleasesCombinedSection = (section) => {
        return normalizeSectionTitle(section?.title) === 'recommended new releases for you today';
    };
    const isPopularRadioSection = (section) => {
        const title = normalizeSectionTitle(section?.title);
        return title === 'popular radio' || title === 'popular radios';
    };
    const isRecentlyPlayedSection = (section) => normalizeSectionTitle(section?.title) === 'recently played';
    const isEpisodesYouMightLikeSection = (section) => {
        const title = normalizeSectionTitle(section?.title);
        return title === 'episodes you might like' || title === 'episode you might like';
    };
    const normalizeArtistNameKey = (value) => {
        if (value === null || value === undefined) {
            return '';
        }
        return value
            .toString()
            .normalize('NFKD')
            .replaceAll(/[\u0300-\u036f]/g, '')
            .replaceAll(/['`´’]/g, '')
            .replaceAll(/[._-]/g, ' ')
            .replaceAll(/\s+/g, ' ')
            .trim()
            .toLowerCase();
    };
    const getItemSource = (item) => (item?.source || '').toString().trim().toLowerCase();
    const getItemType = (item) => (item?.type || '').toString().trim().toLowerCase();
    const getItemId = (item) => (item?.id || '').toString().trim();
    const getArtistDisplayName = (item) => (item?.title || item?.name || '').toString().trim();
    const getArtistFansCount = (item) => toHomeStatNumber(item?.fans ?? item?.followers);
    const isArtistItem = (item) => getItemType(item) === 'artist';
    const hasUsableImage = (item) => {
        const imageHash = item?.md5_image
            || item?.md5
            || item?.imageHash
            || item?.PLAYLIST_PICTURE
            || item?.playlistPicture
            || item?.cover?.md5
            || item?.cover?.MD5
            || item?.background_image?.md5;
        const imageUrl = extractFirstUrl(
            item?.image?.fullUrl
            || item?.image?.full
            || item?.image?.url
            || item?.imageUrl
            || item?.coverUrl
            || item?.image
            || item?.picture
            || item?.cover
            || item?.artwork
            || item?.image?.thumbUrl
            || item?.image?.thumb
            || ''
        );
        return !!(imageHash || imageUrl);
    };
    const sourcePriority = (source) => {
        if (source === 'deezer') return 0;
        if (source === 'spotify') return 1;
        return 2;
    };
    const scoreArtistCard = (item) => {
        let score = 0;
        if (hasUsableImage(item)) score += 4;
        if (getArtistFansCount(item) !== null) score += 3;
        if (getItemId(item)) score += 1;
        if ((item?.target || item?.link || item?.uri || '').toString().trim()) score += 1;
        return score;
    };
    const choosePreferredArtistCard = (existingItem, incomingItem) => {
        const existingScore = scoreArtistCard(existingItem);
        const incomingScore = scoreArtistCard(incomingItem);
        if (incomingScore > existingScore) {
            return incomingItem;
        }
        if (incomingScore < existingScore) {
            return existingItem;
        }

        const existingSource = getItemSource(existingItem);
        const incomingSource = getItemSource(incomingItem);
        const existingPriority = sourcePriority(existingSource);
        const incomingPriority = sourcePriority(incomingSource);
        if (incomingPriority < existingPriority) {
            return incomingItem;
        }
        return existingItem;
    };
    const isSameCrossSourceArtist = (existingItem, incomingItem) => {
        if (!isArtistItem(existingItem) || !isArtistItem(incomingItem)) {
            return false;
        }

        const existingSource = getItemSource(existingItem);
        const incomingSource = getItemSource(incomingItem);
        if (!existingSource || !incomingSource || existingSource === incomingSource) {
            return false;
        }

        const existingNameKey = normalizeArtistNameKey(getArtistDisplayName(existingItem));
        const incomingNameKey = normalizeArtistNameKey(getArtistDisplayName(incomingItem));
        if (!existingNameKey || existingNameKey !== incomingNameKey) {
            return false;
        }

        const existingFans = getArtistFansCount(existingItem);
        const incomingFans = getArtistFansCount(incomingItem);
        if (existingFans !== null && incomingFans !== null) {
            const maxFans = Math.max(Math.abs(existingFans), Math.abs(incomingFans));
            const minFans = Math.max(1, Math.min(Math.abs(existingFans), Math.abs(incomingFans)));
            if ((maxFans / minFans) > 100) {
                return false;
            }
        }

        return true;
    };
    const dedupeMergedPopularArtistItems = (items) => dedupeMergedHomePopularArtistItems(items, {
        getItemSource,
        getItemType,
        getItemId,
        isArtistItem,
        choosePreferredArtistCard,
        normalizeArtistNameKey,
        getArtistDisplayName,
        isSameCrossSourceArtist
    });
    const dedupeSectionItems = (items) => {
        if (!Array.isArray(items) || items.length === 0) {
            return [];
        }

        const normalizeKey = (value) => normalizeArtistNameKey(value);
        const seen = new Set();
        const deduped = [];

        for (const item of items) {
            if (!item || typeof item !== 'object') {
                continue;
            }

            const source = (item.source || '').toString().trim().toLowerCase();
            const type = (item.type || '').toString().trim().toLowerCase();
            const id = (item.id || '').toString().trim();
            const uri = (item.uri || '').toString().trim().toLowerCase();
            const target = (item.target || item.link || '').toString().trim().toLowerCase();
            const title = normalizeKey(item.title || item.name || '');
            const subtitle = normalizeKey(item.subtitle || item.artist || item.artists || item.description || '');

            const candidateKeys = [];
            if (source && type && id) {
                candidateKeys.push(`sid:${source}:${type}:${id}`);
            }
            if (uri) {
                candidateKeys.push(`uri:${uri}`);
            }
            if (target) {
                candidateKeys.push(`target:${target}`);
            }
            if (title) {
                candidateKeys.push(`title:${type}:${title}:${subtitle}`);
            }

            const isDuplicate = candidateKeys.some((key) => seen.has(key));
            if (isDuplicate) {
                continue;
            }

            candidateKeys.forEach((key) => seen.add(key));
            deduped.push(item);
        }

        return deduped;
    };
    const isSpotifyHomeSection = (section) => {
        const source = (section?.source || '').toString().toLowerCase();
        if (source === 'spotify') return true;
        const uri = (section?.uri || '').toString().toLowerCase();
        if (uri.startsWith('spotify:section:')) return true;
        const items = Array.isArray(section?.items) ? section.items : [];
        if (items.some(item => (item?.uri || '').toString().toLowerCase().startsWith('spotify:'))) return true;
        return false;
    };
    sections = preprocessHomeSectionsForRender(sections, {
        isChannelPage,
        normalizeTitle,
        isContinueStreamingSection,
        isPopularArtistsSection,
        extractArtistItems,
        collectSpotifyArtistItemsForContinueMerge,
        dedupeMergedPopularArtistItems,
        isRecommendedForTodaySection,
        isNewReleasesForYouSection,
        isSpotifyHomeSection,
        dedupeSectionItems,
        isRecommendedNewReleasesCombinedSection,
        isPopularRadioSection,
        isEpisodesYouMightLikeSection,
        isRecentlyPlayedSection
    });

    if (!sections.length) {
        renderEmptyHomeSections(container);
        return;
    }

    const orderedSections = orderHomeSectionsForRender(sections, {
        isChannelPage,
        isSpotifyHomeSection,
        normalizeSectionTitle,
        isMadeForYouSection,
        isPopularRadioSection,
        isRecommendedNewReleasesCombinedSection,
        normalizeTitle
    });

    const spaceAwareThreshold = 8;
    const computeSectionRenderMeta = (section) => computeHomeSectionRenderMeta(section, {
        normalizeTitle,
        isPopularRadioSection,
        isGhostHomeItem,
        isChannelPage,
        maxItemsPerSection,
        popularRadioPreviewCount,
        spaceAwareThreshold
    });

    const isSingleCardNewReleaseSection = (normalizedTitle) => {
        if (!normalizedTitle) return false;
        return normalizedTitle.startsWith('new release')
            || normalizedTitle.startsWith('new releases')
            || normalizedTitle === 'recommended new releases for you today'
            || normalizedTitle.includes('nouveaut')
            || normalizedTitle.includes('novedad');
    };

    const sectionsToRender = buildHomeSectionsToRender(
        orderedSections,
        computeSectionRenderMeta,
        isSingleCardNewReleaseSection
    );

    if (!sectionsToRender.length) {
        renderEmptyHomeSections(container);
        return;
    }

    homeTrendingWatchMetaCache.clear();
    lazyImageObserver.disconnect();
    homeDeferredRowObserver?.disconnect();
    homeDeferredRowRenders.clear();
    const trendingIndex = sectionsToRender.findIndex(entry => entry.meta.isTrendingSongs);
    homeTrendingRenderEntry = trendingIndex < 0 || isChannelPage ? null : { entry: sectionsToRender[trendingIndex], index: trendingIndex };
    container.innerHTML = sectionsToRender
        .map((entry, index) => renderHomeSectionEntry(entry, index, isChannelPage))
        .join('');
    if (!isChannelPage) {
        if (!sectionsToRender.some(entry => entry.meta.isTrendingSongs)) {
            container.insertAdjacentHTML('afterbegin', `<div class="home-section" id="home-trending">${renderHomeTrendingHeading('<div class="home-section-title">Trending Songs</div>')}<div class="home-trending-grid">${renderHomeTrendingSectionContent()}</div></div>`);
        }
        container.querySelector('#home-categories')?.insertAdjacentHTML('afterend', renderYouTubeFeaturedPlaylists());
        container.querySelector('#home-categories')?.insertAdjacentHTML('afterend', renderAudiomackTopPlaylists());
        container.insertAdjacentHTML('beforeend', renderYouTubeHomeRows());
        container.insertAdjacentHTML('beforeend', renderAppleHomeRows());
        const updated = container.querySelector('[data-apple-role="updated-playlists"]');
        if (updated) container.querySelector('#home-popular-radio')?.after(updated);
    }

    setupHomeFilters(sectionsToRender.map(entry => entry.section));
    scheduleHomeTrendingTrackMappingWarmup();
    if (homeTrendingProvider === 'audiomack') primeAudiomackTrendingTrackMappings();
}

function renderPopularRadioSeeMoreCard() {
    return `
        <a class="playlist-card playlist-card--playlist playlist-card--see-more" href="/Spotify/PopularRadio">
            <div class="playlist-image playlist-image--see-more">
                <span class="playlist-image--see-more-label">See more</span>
            </div>
            <div class="playlist-title"><span class="home-marquee">Popular Radio</span></div>
            <div class="playlist-meta"><span class="home-marquee">Open full list</span></div>
        </a>
    `;
}

function cacheHomeTrendingWatchMeta(section, items) {
    const title = (section?.title || '').toString().trim();
    if (!title) {
        return '';
    }
    const normalizedTitle = title.toLowerCase();
    if (normalizedTitle !== 'trending songs' && normalizedTitle !== 'top songs') {
        return '';
    }

    const sectionSource = (section?.source || '').toString().trim().toLowerCase();
    const hasSpotifyItems = Array.isArray(items)
        && items.some(item => (item?.source || '').toString().trim().toLowerCase() === 'spotify');
    if (sectionSource !== 'spotify' && !hasSpotifyItems) {
        return '';
    }

    const sourceId = HOME_TRENDING_SPOTIFY_SOURCE_ID;
    const key = `home-trending-watch-${homeTrendingWatchSeq++}`;
    homeTrendingWatchMetaCache.set(key, {
        source: 'spotify',
        sourceId,
        name: title,
        imageUrl: extractHomeTrendingSectionImageUrl(items),
        description: 'Spotify home feed trending songs',
        trackCount: Array.isArray(items) ? items.length : null
    });
    return key;
}

function extractHomeTrendingSectionImageUrl(items) {
    if (!Array.isArray(items) || items.length === 0) {
        return '';
    }

    for (const item of items) {
        const candidate = upgradeSpotifyImageUrl(extractFirstUrl(
            extractSpotifyCoverUrl(item)
            || item.image?.fullUrl
            || item.image?.full
            || item.image?.url
            || item.imageUrl
            || item.coverUrl
            || item.image
            || item.picture
            || item.cover
            || item.artwork
            || item.image?.thumbUrl
            || item.image?.thumb
            || ''
        ));
        if (candidate) {
            return candidate;
        }
    }

    return '';
}

function openHomeTrendingTracklist(button) {
    const watchKey = button?.dataset?.homeTrendingTracklist || '';
    const watchMeta = watchKey && homeTrendingWatchMetaCache.has(watchKey)
        ? homeTrendingWatchMetaCache.get(watchKey)
        : null;
    const sourceId = (watchMeta?.sourceId || HOME_TRENDING_SPOTIFY_SOURCE_ID).toString().trim() || HOME_TRENDING_SPOTIFY_SOURCE_ID;
    globalThis.location.href = `/Tracklist?id=${encodeURIComponent(sourceId)}&type=playlist&source=spotify`;
}

function setupHomeFilters(sections) {
    sections.forEach((section, index) => {
        const layoutRaw = (section.layout || '').toString().toLowerCase();
        const filter = section.filter || null;
        if (layoutRaw !== 'filterable-grid' || !Array.isArray(filter?.options)) {
            return;
        }
        const defaultId = filter.default_option_id || filter.options[0]?.id || '';
        const container = document.querySelector(`.home-filters[data-filter-group="home-filter-${index}"]`);
        const sectionEl = container?.closest('.home-section');
        if (!container || !sectionEl) return;
        const buttons = Array.from(container.querySelectorAll('.home-filter-btn'));
        const items = Array.from(sectionEl.querySelectorAll('.home-filtered-item'));
        const applyFilter = (id) => {
            buttons.forEach(btn => btn.classList.toggle('active', btn.dataset.filterId === id));
            items.forEach(el => {
                const ids = (el.dataset.filterIds || '').split(',').filter(Boolean);
                const visible = !ids.length || ids.includes(id);
                el.classList.toggle('is-visible', visible);
            });
        };
        buttons.forEach(btn => btn.addEventListener('click', () => applyFilter(btn.dataset.filterId || '')));
        applyFilter(defaultId);
    });
}

function buildDeezerImageUrl(imageHash, type = 'cover') {
    if (!imageHash) {
        return '';
    }
    if (typeof imageHash === 'string' && (imageHash.startsWith('http://') || imageHash.startsWith('https://'))) {
        return imageHash;
    }
    const safeHash = String(imageHash).trim();
    if (!safeHash) {
        return '';
    }
    return `https://e-cdns-images.dzcdn.net/images/${type}/${safeHash}/1000x1000-000000-80-0-0.jpg`;
}

function buildDeezerImageUrlWithSize(imageHash, type = 'cover', size = 1000, quality = 80) {
    if (!imageHash) {
        return '';
    }
    if (typeof imageHash === 'string' && (imageHash.startsWith('http://') || imageHash.startsWith('https://'))) {
        return imageHash;
    }
    const safeHash = String(imageHash).trim();
    if (!safeHash) {
        return '';
    }
    return `https://e-cdns-images.dzcdn.net/images/${type}/${safeHash}/${size}x${size}-000000-${quality}-0-0.jpg`;
}

function buildDeezerLogoUrlWithSize(imageHash, type = 'misc', height = 208, quality = 100) {
    if (!imageHash) {
        return '';
    }
    const safeHash = String(imageHash).trim();
    if (!safeHash) {
        return '';
    }
    return `https://e-cdns-images.dzcdn.net/images/${type}/${safeHash}/${height}x0-none-${quality}-0-0.png`;
}

function upgradeSpotifyImageUrl(url) {
    if (!url || typeof url !== 'string') {
        return url || '';
    }
    if (!/scdn\.co\/image\//i.test(url)) {
        return url;
    }
    if (url.includes('ab6765630000f68d')) {
        return url.replace('ab6765630000f68d', 'ab6765630000ba8a');
    }
    return url;
}

function extractSpotifyCoverUrl(item) {
    if (!item) {
        return '';
    }
    return extractFirstUrl(
        item.coverUrl
        || item.imageUrl
        || item.image
        || item.picture
        || item.images
        || item.artwork
        || item.cover
        || item.image?.images
        || item.cover?.images
        || item.images?.items
        || item.images?.sources
        || ''
    );
}

function extractFirstUrl(value) {
    if (!value) {
        return '';
    }
    if (typeof value === 'string') {
        return value;
    }
    if (Array.isArray(value)) {
        for (const entry of value) {
            const found = extractFirstUrl(entry);
            if (found) {
                return found;
            }
        }
        return '';
    }
    if (typeof value === 'object') {
        return extractFirstUrl(
            value.url
            || value.fullUrl
            || value.full
            || value.thumbUrl
            || value.thumb
            || value.image
            || value.cover
            || value.artwork
            || value.sources
            || value.items
            || ''
        );
    }
    return '';
}

function toHomeStatNumber(value) {
    if (typeof value === 'number' && Number.isFinite(value)) {
        return Math.trunc(value);
    }
    if (typeof value === 'string') {
        const trimmed = value.trim();
        if (!trimmed) {
            return null;
        }
        const normalized = trimmed.replaceAll(/[^\d-]/g, '');
        if (!normalized || normalized === '-') {
            return null;
        }
        const parsed = Number.parseInt(normalized, 10);
        return Number.isFinite(parsed) ? parsed : null;
    }
    return null;
}

function formatHomeStatNumber(value) {
    const numeric = toHomeStatNumber(value);
    if (numeric === null) {
        return '';
    }
    const abs = Math.abs(numeric);
    const grouped = abs.toLocaleString('en-US').replaceAll(',', ' ');
    return numeric < 0 ? `-${grouped}` : grouped;
}

function normalizeHomeStatLabel(label) {
    const normalized = (label || '').toString().trim().toLowerCase();
    if (!normalized) {
        return '';
    }
    if (normalized.startsWith('follow') || normalized.startsWith('fan')) {
        return 'fans';
    }
    if (normalized.startsWith('track') || normalized.startsWith('song')) {
        return 'tracks';
    }
    return normalized;
}

function normalizeHomeSubtitle(item, subtitleValue) {
    const itemType = (item?.type || '').toString().trim().toLowerCase();
    const directFans = toHomeStatNumber(item?.fans ?? item?.followers);
    if (itemType === 'artist' && directFans !== null) {
        return `${formatHomeStatNumber(directFans)} fans`;
    }

    let subtitle = (subtitleValue || '').toString().trim();
    if (!subtitle) {
        return '';
    }

    subtitle = subtitle.replaceAll(/\bfollowers?\b/gi, 'fans');
    subtitle = subtitle.replaceAll(/(\d[\d\s,._-]{0,64})\s*(tracks?|songs?|fans?|followers?)/gi, (_, numberPart, labelPart) => {
        const formatted = formatHomeStatNumber(numberPart);
        const label = normalizeHomeStatLabel(labelPart);
        if (!formatted) {
            return `${String(numberPart).trim()} ${label}`.trim();
        }
        return `${formatted} ${label}`.trim();
    });

    if (itemType === 'artist') {
        const parsedFromSubtitle = toHomeStatNumber(subtitle);
        if (parsedFromSubtitle !== null) {
            return `${formatHomeStatNumber(parsedFromSubtitle)} fans`;
        }
    }

    return subtitle;
}

function isGhostHomeItem(item) {
    if (!item) {
        return true;
    }

    const type = (item.type || '').toString().trim().toLowerCase();
    const isCardType = type === 'playlist'
        || type === 'album'
        || type === 'artist'
        || type === 'show'
        || type === 'episode'
        || type === 'track'
        || type === 'smarttracklist'
        || type === 'station'
        || type === '';
    if (!isCardType) {
        return false;
    }

    const titleRaw = (item.title || item.name || '').toString().trim();
    if (titleRaw) {
        return false;
    }

    const trackCount = toHomeStatNumber(item.nb_tracks ?? item.trackCount ?? item.track_count);
    const fanCount = toHomeStatNumber(item.fans ?? item.followers);
    if (trackCount === 0 && fanCount === 0) {
        return true;
    }

    const subtitleRaw = normalizeHomeSubtitle(item, item.subtitle || item.description || '');
    if (/\b0\s*tracks?\b/i.test(subtitleRaw) && /\b0\s*fans?\b/i.test(subtitleRaw)) {
        return true;
    }

    const hasRoutingTarget = !!(
        (item.id || '').toString().trim()
        || (item.target || '').toString().trim()
        || (item.link || '').toString().trim()
        || (item.uri || '').toString().trim()
    );
    return !hasRoutingTarget;
}

function getHomeItemType(item) {
    return (item?.type || '').toString().toLowerCase();
}

function registerHomeSpotifyCard(item) {
    const isSpotifyItem = (item?.source || '').toString().toLowerCase() === 'spotify';
    if (!isSpotifyItem) {
        return {
            isSpotifyItem: false,
            spotifyAttr: '',
            clickAttr: ` onclick="${escapeHtml(buildHomeClick(item))}"`
        };
    }

    const spotifyItemKey = `spotify-item-${spotifyHomeItemSeq++}`;
    spotifyHomeItemCache.set(spotifyItemKey, item);
    return {
        isSpotifyItem: true,
        spotifyAttr: ` data-spotify-item="${spotifyItemKey}"`,
        clickAttr: ''
    };
}

function resolveHomeItemImage(item, thumbSize) {
    const imageType = item.picture_type || item.pictureType || item.imageType || 'cover';
    const imageHash = item.md5_image || item.md5 || item.imageHash || item.PLAYLIST_PICTURE || item.playlistPicture || item.cover?.md5 || item.cover?.MD5 || item.background_image?.md5;
    return upgradeSpotifyImageUrl(extractFirstUrl(
        item.image?.fullUrl
        || item.image?.full
        || item.image?.url
        || item.imageUrl
        || item.coverUrl
        || item.image
        || item.picture
        || item.cover
        || item.artwork
        || item.image?.thumbUrl
        || item.image?.thumb
        || buildDeezerImageUrlWithSize(imageHash, imageType, thumbSize, 80)
        || buildDeezerImageUrl(imageHash, imageType)
        || ''
    ));
}

function resolveHomeFallbackIcon(itemType) {
    if (itemType === 'artist') {
        return '👤';
    }
    if (itemType === 'playlist') {
        return '🎵';
    }
    if (itemType === 'album') {
        return '💿';
    }
    return '✨';
}

function buildHomePlaylistBadges(item, subtitleRaw) {
    if (getHomeItemType(item) !== 'playlist') {
        return [];
    }

    const playlistTracks = item.nb_tracks ?? item.trackCount ?? item.track_count;
    const playlistFans = item.fans ?? item.followers;
    const subtitleHasCounts = /track|fan/i.test(subtitleRaw);
    const parsedPlaylistTracks = toHomeStatNumber(playlistTracks);
    const parsedPlaylistFans = toHomeStatNumber(playlistFans);
    const playlistFlags = [];
    if (typeof item.public === 'boolean') {
        playlistFlags.push({
            label: item.public ? 'Public' : 'Private',
            className: item.public ? 'playlist-badge--public' : 'playlist-badge--private'
        });
    }
    if (item.collaborative === true) {
        playlistFlags.push({
            label: 'Collaborative',
            className: 'playlist-badge--collab'
        });
    }

    if (subtitleHasCounts) {
        return playlistFlags;
    }

    // Audiomack cards stay consistent with every other platform's home rows:
    // title + owner only, no track-count badge (other providers do not show one).
    const isAudiomackItem = (item?.source || '').toString().toLowerCase() === 'audiomack';
    const statBadges = [
        isAudiomackItem || parsedPlaylistTracks === null ? null : { label: `${formatHomeStatNumber(parsedPlaylistTracks)} tracks` },
        parsedPlaylistFans === null ? null : { label: `${formatHomeStatNumber(parsedPlaylistFans)} fans` }
    ].filter(Boolean);
    return [...statBadges, ...playlistFlags];
}

function renderHomePlaylistBadgesMarkup(badges) {
    if (!Array.isArray(badges) || badges.length === 0) {
        return '';
    }

    const badgeItems = badges.map(badge => {
        const label = escapeHtml(badge.label || '');
        const className = badge.className ? ` ${badge.className}` : '';
        return `<span class="playlist-badge${className}">${label}</span>`;
    }).join('');
    return `<div class="playlist-badges">${badgeItems}</div>`;
}

function renderHomeChannelCard(item, title, image, fallbackIcon, spotifyAttr, clickAttr) {
    const artStyle = image ? `style="background-image: url('${image}');"` : '';
    return `
        <div class="channel-card"${spotifyAttr}${clickAttr}>
            <div class="channel-card-title">${title}</div>
            <div class="channel-card-art" ${artStyle}>${image ? '' : fallbackIcon}</div>
        </div>
    `;
}

function renderHomeShowCard(title, image, fallbackIcon, spotifyAttr, clickAttr) {
    const artStyle = image ? `style="background-image: url('${image}');"` : '';
    return `
        <div class="show-card"${spotifyAttr}${clickAttr}>
            <div class="show-art" ${artStyle}>${image ? '' : fallbackIcon}</div>
            <div class="show-title">${title}</div>
        </div>
    `;
}

function renderHomeDefaultCard(card) {
    const {
        item,
        title,
        subtitle,
        badges,
        image,
        logoImage,
        fallbackIcon,
        spotifyAttr,
        clickAttr
    } = card;
    const itemType = getHomeItemType(item);
    const needsSquare = itemType === 'artist' || itemType === 'channel';
    const imageClass = needsSquare ? 'playlist-image square-art' : 'playlist-image';
    const cardClass = `playlist-card${itemType === 'playlist' ? ' playlist-card--playlist' : ''}`;
    const channelBg = item.background_color ? `background-color: ${item.background_color};` : '';
    const channelBgStyle = channelBg ? `style="${channelBg}"` : '';
    const imageStyle = `style="${channelBg}background-image: url('${image}'); background-size: cover; background-position: center;"`;
    let logoMarkup = '';
    if (logoImage) {
        logoMarkup = `<img class="channel-logo" src="${logoImage}" alt="">`;
    } else if (!image) {
        logoMarkup = fallbackIcon;
    }

    return `
        <div class="${cardClass}"${spotifyAttr}${clickAttr}>
            <div class="${imageClass}" ${channelBgStyle} ${imageStyle}>
                ${logoMarkup}
            </div>
            <div class="playlist-title"><span class="home-marquee">${title}</span></div>
            ${subtitle ? `<div class="playlist-meta"><span class="home-marquee">${subtitle}</span></div>` : ''}
            ${renderHomePlaylistBadgesMarkup(badges)}
        </div>
    `;
}

function renderHomeItem(item) {
    if (!item) {
        return '';
    }

    const itemType = getHomeItemType(item);
    const { spotifyAttr, clickAttr } = registerHomeSpotifyCard(item);
    const thumbSize = itemType === 'artist' || itemType === 'channel' ? 140 : 250;
    const image = resolveHomeItemImage(item, thumbSize);
    const logoHash = item.logo || item.logo_image?.md5 || item.logo_image?.MD5;
    const logoImage = logoHash ? buildDeezerLogoUrlWithSize(logoHash, 'misc', 52, 100) : '';
    const titleRaw = (item.title || item.name || '').toString().trim();
    if (!titleRaw) {
        return '';
    }
    const title = escapeHtml(titleRaw);
    const subtitleRaw = normalizeHomeSubtitle(item, item.subtitle || '');
    const subtitle = escapeHtml(subtitleRaw);
    const badges = buildHomePlaylistBadges(item, subtitleRaw);
    const fallbackIcon = resolveHomeFallbackIcon(itemType);

    if (itemType === 'channel') {
        return renderHomeChannelCard(item, title, image, fallbackIcon, spotifyAttr, clickAttr);
    }
    if (itemType === 'show') {
        return renderHomeShowCard(title, image, fallbackIcon, spotifyAttr, clickAttr);
    }

    return renderHomeDefaultCard({
        item,
        title,
        subtitle,
        badges,
        image,
        logoImage,
        fallbackIcon,
        spotifyAttr,
        clickAttr
    });
}

function buildHomeTrendingCardInteractivity(item) {
    const isSpotifyItem = (item?.source || '').toString().toLowerCase() === 'spotify';
    if (isSpotifyItem) {
        const spotifyItemKey = `spotify-item-${spotifyHomeItemSeq++}`;
        spotifyHomeItemCache.set(spotifyItemKey, item);
        return {
            spotifyAttr: ` data-spotify-item="${spotifyItemKey}"`,
            clickAttr: '',
            clickableAttr: ''
        };
    }

    return {
        spotifyAttr: '',
        clickAttr: ` onclick="${escapeHtml(buildHomeClick(item))}"`,
        clickableAttr: ' data-home-clickable="true"'
    };
}

function resolveHomeTrendingCover(item) {
    const imageType = item.picture_type || item.pictureType || item.imageType || 'cover';
    const imageHash = item.md5_image || item.md5 || item.imageHash || item.cover?.md5 || item.cover?.MD5;
    return upgradeSpotifyImageUrl(extractFirstUrl(
        extractSpotifyCoverUrl(item)
        || item.image?.fullUrl
        || item.image?.full
        || item.image?.url
        || item.imageUrl
        || item.coverUrl
        || item.image
        || item.picture
        || item.cover
        || item.artwork
        || item.image?.thumbUrl
        || item.image?.thumb
        || buildDeezerImageUrlWithSize(imageHash, imageType, 250, 80)
        || buildDeezerImageUrl(imageHash, imageType)
        || ''
    ));
}

function resolveHomeTrendingDeezerTrackId(item, itemSource, itemType) {
    const mappedDeezerId = String(item?.deezerId || '').trim();
    if (/^\d+$/.test(mappedDeezerId)) {
        return mappedDeezerId;
    }

    if (itemSource === 'deezer' && itemType === 'track' && item.id) {
        return String(item.id);
    }

    const itemTarget = (item?.target || '').toString();
    const targetTrackMatch = itemTarget.match(/\/track\/(\d+)/i);
    return targetTrackMatch ? targetTrackMatch[1] : '';
}

function resolveHomeTrendingSpotifyTrackUrl(item, itemSource, itemType) {
    if (itemSource !== 'spotify') {
        return '';
    }

    const existing = spotifyUrlHelpers.buildSpotifyWebUrl(item.uri || item.url || item.sourceUrl || '');
    if (existing) {
        return existing;
    }
    if (itemType === 'track' && item.id) {
        return `https://open.spotify.com/track/${encodeURIComponent(String(item.id))}`;
    }
    return '';
}

function isAudiomackTrendingUrl(value) {
    const text = String(value || '').trim();
    if (!text) {
        return false;
    }
    let parsed;
    try {
        parsed = new URL(text);
    } catch {
        return false;
    }
    if (parsed.protocol !== 'https:' && parsed.protocol !== 'http:') {
        return false;
    }
    const hostname = (parsed.hostname || '').toLowerCase();
    return (hostname === 'audiomack.com' || hostname.endsWith('.audiomack.com'))
        && parsed.pathname.length > 1;
}

function buildHomeTrendingPlayAttributes(item, deezerTrackId, spotifyTrackUrl, previewUrl) {
    const deezerPlaybackContext = normalizeHomeDeezerPlaybackContext({
        streamTrackId: item.stream_track_id || item.streamTrackId || '',
        trackToken: item.track_token || item.trackToken || '',
        md5origin: item.md5_origin || item.md5Origin || item.md5origin || '',
        mv: item.media_version || item.mediaVersion || item.mv || ''
    });
    const playAttrs = [];
    playAttrs.push('data-home-trending-track="true"');
    if (String(item.source || '').toLowerCase() === 'ytmusic' && /^[A-Za-z0-9_-]{11}$/.test(String(item.id || item.videoId || ''))) {
        playAttrs.push(`data-youtube-id="${escapeHtml(item.id || item.videoId)}"`, `data-cover="${escapeHtml(item.coverUrl || item.image || '')}"`);
    }
    if (String(item.source || '').toLowerCase() === 'audiomack') {
        const audiomackUrl = String(item.url || item.externalUrl || '').trim();
        if (audiomackUrl && isAudiomackTrendingUrl(audiomackUrl)) {
            playAttrs.push(`data-audiomack-url="${escapeHtml(audiomackUrl)}"`, 'data-audiomack-source="true"');
        }
    }

    if (deezerTrackId) {
        playAttrs.push(`data-deezer-id="${escapeHtml(deezerTrackId)}"`);
        appendHomeTrendingDeezerContextAttributes(playAttrs, deezerPlaybackContext);
    }
    appendHomeTrendingUrlAttributes(playAttrs, spotifyTrackUrl, previewUrl);
    appendHomeTrendingTrackMetadataAttributes(playAttrs, item);

    return playAttrs;
}

function appendHomeTrendingDeezerContextAttributes(playAttrs, deezerPlaybackContext) {
    if (!deezerPlaybackContext) {
        return;
    }

    playAttrs.push(
        `data-stream-track-id="${escapeHtml(deezerPlaybackContext.streamTrackId)}"`,
        `data-track-token="${escapeHtml(deezerPlaybackContext.trackToken)}"`
    );
    if (deezerPlaybackContext.md5origin) {
        playAttrs.push(`data-md5-origin="${escapeHtml(deezerPlaybackContext.md5origin)}"`);
    }
    if (deezerPlaybackContext.mv) {
        playAttrs.push(`data-media-version="${escapeHtml(deezerPlaybackContext.mv)}"`);
    }
}

function appendHomeTrendingUrlAttributes(playAttrs, spotifyTrackUrl, previewUrl) {
    if (spotifyTrackUrl) {
        playAttrs.push(`data-spotify-url="${escapeHtml(spotifyTrackUrl)}"`);
    }
    if (previewUrl) {
        playAttrs.push(`data-preview-url="${escapeHtml(previewUrl)}"`);
    }
}

function appendHomeTrendingTrackMetadataAttributes(playAttrs, item) {
    const metadata = extractHomeTrendingTrackMetadata(item);
    if (metadata.title) {
        playAttrs.push(`data-track-title="${escapeHtml(metadata.title)}"`);
    }
    if (metadata.artist) {
        playAttrs.push(`data-track-artist="${escapeHtml(metadata.artist)}"`);
    }
    if (metadata.album) {
        playAttrs.push(`data-track-album="${escapeHtml(metadata.album)}"`);
    }
    if (metadata.isrc) {
        playAttrs.push(`data-track-isrc="${escapeHtml(metadata.isrc)}"`);
    }
    if (metadata.durationMs > 0) {
        playAttrs.push(`data-track-duration-ms="${metadata.durationMs}"`);
    }
}

function extractHomeTrendingTrackMetadata(item) {
    const title = (item.name || item.title || '').toString().trim();
    const artist = (item.artists || item.artist || item.ownerName || item.owner || '').toString().trim();
    const album = (item.albumName || item.album || item.releaseName || '').toString().trim();
    const isrc = (item.isrc || item.ISRC || item.trackIsrc || '').toString().trim();
    const durationMsRaw = Number.parseInt(
        String(item.duration_ms || item.durationMs || (Number.isFinite(item.duration) ? Math.round(Number(item.duration) * 1000) : 0)),
        10
    );
    const durationMs = Number.isFinite(durationMsRaw) && durationMsRaw > 0 ? durationMsRaw : 0;

    return {
        title,
        artist,
        album,
        isrc,
        durationMs
    };
}

function buildHomeTrendingPlayButton(canPlay, playAttributes, altText) {
    if (!canPlay) {
        return '';
    }

    return `
        <button class="home-top-song-item__play" type="button" ${playAttributes.join(' ')} aria-label="Play ${altText} preview" onclick="event.preventDefault(); event.stopPropagation(); event.stopImmediatePropagation(); playHomeTrendingTrackInApp(this); return false;">
            <span class="playback-glyph" aria-hidden="true">
                <svg class="playback-icon playback-icon--play" viewBox="0 0 24 24" focusable="false">
                    <path d="M8 5v14l11-7z"></path>
                </svg>
                <svg class="playback-icon playback-icon--pause" viewBox="0 0 24 24" focusable="false">
                    <path d="M7 5h4v14H7zM13 5h4v14h-4z"></path>
                </svg>
            </span>
        </button>
    `;
}

function renderHomeTrendingSongItem(item) {
    if (!item) {
        return '';
    }

    const { spotifyAttr, clickAttr, clickableAttr } = buildHomeTrendingCardInteractivity(item);
    const cover = resolveHomeTrendingCover(item);

    const titleRaw = (item.name || item.title || '').toString().trim();
    const title = escapeHtml(titleRaw || 'Untitled');
    const subtitle = escapeHtml(buildHomeTrendingSubtitle(item));
    const altText = escapeHtml(titleRaw || 'track');
    const itemSource = (item.source || '').toString().toLowerCase();
    const itemType = (item.type || '').toString().toLowerCase();
    const deezerTrackId = resolveHomeTrendingDeezerTrackId(item, itemSource, itemType);
    const previewUrl = (item.preview_url || item.previewUrl || item.preview || '').toString().trim();
    const spotifyTrackUrl = resolveHomeTrendingSpotifyTrackUrl(item, itemSource, itemType);
    const canPlay = Boolean(deezerTrackId || spotifyTrackUrl || previewUrl || (itemSource === 'ytmusic' && /^[A-Za-z0-9_-]{11}$/.test(String(item.id || item.videoId || ''))) || (itemSource === 'audiomack' && isAudiomackTrendingUrl(item.url)));
    const coverMarkup = cover
        ? `<img src="${escapeHtml(cover)}" alt="${altText}" loading="lazy" decoding="async" />`
        : '<div class="home-top-song-item__placeholder"></div>';
    const playAttrs = buildHomeTrendingPlayAttributes(item, deezerTrackId, spotifyTrackUrl, previewUrl);
    const thumbClickAttrs = canPlay
        ? `data-home-play-thumb="true" ${playAttrs.join(' ')} onclick="event.preventDefault(); event.stopPropagation(); event.stopImmediatePropagation(); playHomeTrendingTrackInApp(this); return false;"`
        : '';
    const playButton = buildHomeTrendingPlayButton(canPlay, playAttrs, altText);

    return `
        <div class="home-top-song-item"${spotifyAttr}${clickAttr}${clickableAttr}>
            <div class="home-top-song-item__thumb" ${thumbClickAttrs}>
                ${coverMarkup}
                ${playButton}
            </div>
            <div class="home-top-song-item__info">
                <div class="home-top-song-item__title">${title}</div>
                ${subtitle ? `<div class="home-top-song-item__album">${subtitle}</div>` : ''}
            </div>
        </div>
    `;
}

function buildHomeTrendingSubtitle(item) {
    if (!item) {
        return '';
    }

    const explicit = (item.subtitle || item.description || '').toString().trim();
    const album = (item.albumName || item.album || item.releaseName || '').toString().trim();
    if (explicit) {
        if (album && !explicit.toLowerCase().includes(album.toLowerCase())) {
            return `${explicit} • ${album}`;
        }
        return explicit;
    }

    const artists = (item.artists || item.artist || item.ownerName || item.owner || '').toString().trim();
    const meta = [];
    if (artists) {
        meta.push(artists);
    }
    if (album && album.toLowerCase() !== artists.toLowerCase()) {
        meta.push(album);
    }
    return meta.join(' • ');
}

function renderDiscoveryItem(item) {
    if (!item) {
        return '';
    }
    const imageType = item.picture_type || item.pictureType || item.imageType || 'cover';
    const imageHash = item.md5_image || item.md5 || item.imageHash || item.cover?.md5 || item.cover?.MD5;
    const image = buildDeezerImageUrlWithSize(imageHash, imageType, 500, 90);
    const pictures = Array.isArray(item.pictures) ? item.pictures.slice(0, 2) : [];
    const collagePictures = pictures.length === 1 ? [pictures[0], pictures[0]] : pictures;
    const collage = collagePictures.length >= 1
        ? `<div class="discover-collage">
            ${collagePictures.map(pic => {
                const url = buildDeezerImageUrlWithSize(pic.md5, pic.type || 'artist', 500, 90);
                return `<div style="background-image: url('${url}')"></div>`;
            }).join('')}
           </div>`
        : '';
    const subtitle = escapeHtml(item.subtitle || '');
    const coverTitle = escapeHtml(item.cover_title || item.caption || item.label || item.title || '');
    const avatarImage = collagePictures[0]?.md5
        ? buildDeezerImageUrlWithSize(collagePictures[0].md5, collagePictures[0].type || 'artist', 1000, 90)
        : image;
    const heroImage = collagePictures[1]?.md5
        ? buildDeezerImageUrlWithSize(collagePictures[1].md5, collagePictures[1].type || 'artist', 1000, 90)
        : (avatarImage || image);
    const click = buildDiscoverClick(item, avatarImage, heroImage);
    const coverStyle = collage ? '' : `background-image: url('${image}'); background-size: cover; background-position: center;`;
    return `
        <div class="discover-card" onclick="${escapeHtml(click)}">
            <div class="discover-cover" style="${coverStyle}">
                ${collage}
                ${coverTitle ? `<div class="discover-banner">${coverTitle}</div>` : ''}
            </div>
            ${subtitle ? `<div class="discover-subtitle">${subtitle}</div>` : ''}
        </div>
    `;
}

const renderTopGenresItem = globalThis.HomeViewHelpers.renderTopGenresItem;
const buildSpotifyBrowseClick = globalThis.HomeViewHelpers.buildSpotifyBrowseClick;
const buildHomeClick = globalThis.HomeViewHelpers.buildHomeClick;

function buildDiscoverClick(item, avatarImage, heroImage) {
    if (!item) {
        return 'void(0)';
    }

    const source = (item.source || '').toString().toLowerCase();
    const type = (item.type || '').toString().toLowerCase();
    const extraParams = new URLSearchParams();
    if (avatarImage) {
        extraParams.set('discoverAvatar', avatarImage);
    }
    if (heroImage) {
        extraParams.set('discoverHero', heroImage);
    }

    const tracklistPrefixes = new Map([
        ['/playlist/', 'playlist'],
        ['/album/', 'album'],
        ['/smarttracklist/', 'smarttracklist']
    ]);
    const target = (item.target || '').toString();
    for (const [prefix, targetType] of tracklistPrefixes.entries()) {
        if (target.startsWith(prefix)) {
            const id = target.replace(prefix, '');
            const qs = new URLSearchParams();
            qs.set('id', id);
            qs.set('type', targetType);
            extraParams.forEach((value, key) => qs.set(key, value));
            return `globalThis.location.href='/Tracklist?${qs.toString()}'`;
        }
    }

    const tracklistTypes = new Set(['playlist', 'album', 'show', 'smarttracklist']);
    if (source === 'spotify') {
        const spotifyType = type || 'playlist';
        const qs = new URLSearchParams();
        qs.set('id', item.id || '');
        qs.set('type', spotifyType);
        qs.set('source', 'spotify');
        extraParams.forEach((value, key) => qs.set(key, value));
        return `globalThis.location.href='/Tracklist?${qs.toString()}'`;
    }
    if (tracklistTypes.has(type)) {
        const qs = new URLSearchParams();
        qs.set('id', item.id || '');
        qs.set('type', type);
        extraParams.forEach((value, key) => qs.set(key, value));
        return `globalThis.location.href='/Tracklist?${qs.toString()}'`;
    }

    return buildHomeClick(item);
}

function mergeSpotifyCategories(deezerItems, limit) {
    const baseItems = Array.isArray(deezerItems) ? deezerItems.slice() : [];
    const targetPerPlatform = 7;
    const deezerSlice = baseItems.slice(0, targetPerPlatform);
    const spotifyItems = spotifyHomeCategories
        .filter(item => !/podcast/i.test(item.name || item.title || ''))
        .slice(0, targetPerPlatform);
    const merged = deezerSlice.concat(spotifyItems);
    return limit ? merged.slice(0, limit) : merged;
}

function openTracklist(id, type) {
    globalThis.location.href = `/Tracklist?id=${id}&type=${encodeURIComponent(type)}`;
}

function openSpotifyTracklist(id, type) {
    globalThis.location.href = `/Tracklist?id=${encodeURIComponent(id)}&type=${encodeURIComponent(type)}&source=spotify`;
}

globalThis.openSpotifyArtistFallback = globalThis.HomeViewHelpers.openSpotifyArtistFallback;
globalThis.openSpotifyArtist = globalThis.HomeViewHelpers.openSpotifyArtist;

function openArtist(id) {
    globalThis.location.href = `/Artist?id=${id}&source=deezer`;
}

function buildHomeChannelUrl(target, layout) {
    if (!target) {
        return '#';
    }
    const normalized = target.toString().replace(/^\//, '');
    const params = new URLSearchParams();
    params.set('channel', normalized);
    if (layout) {
        params.set('layout', layout);
    }
    return `/Home?${params.toString()}`;
}

function openHomeChannel(target, layout) {
    const url = buildHomeChannelUrl(target, layout);
    if (url && url !== '#') {
        globalThis.location.href = url;
    }
}

function escapeHtml(text) {
    return String(text ?? '')
        .replace(/&/g, '&amp;')
        .replace(/</g, '&lt;')
        .replace(/>/g, '&gt;')
        .replace(/"/g, '&quot;')
        .replace(/'/g, '&#39;');
}

// Load data when page loads

// EXACT PORT: Auto-login functionality like deezspotag main.ts
async function checkAutoLogin() {
    try {
        console.log('Checking for auto-login...');
        
        const response = await fetch('/api/connect');
        const data = await response.json();
        
        console.log('Connect response:', data);
        
        // EXACT PORT: Handle auto-login like deezspotag main.ts
        if (data.autologin && data.singleUser?.hasStoredCredentials) {
            console.log('Auto-login required, attempting server-side auto-login...');
            const result = await attemptAutoLogin();
            return result?.status === 1 || result?.status === 2 || result?.status === 3;
        }
        return false;
    } catch (error) {
        console.error('Error checking auto-login:', error);
        return false;
    }
}

// EXACT PORT: Auto-login function like deezspotag main.ts
async function attemptAutoLogin() {
    try {
        console.log('Attempting stored auto-login...');
        
        const response = await fetch('/api/login/auto-login', {
            method: 'POST',
            headers: {
                'Content-Type': 'application/json'
            }
        });
        
        const result = await response.json();
        console.log('Auto-login result:', result);
        
        if (result.status === 1 || result.status === 3) {
            // Login successful
            console.log('Auto-login successful');
        } else if (result.status === 2) {
            // Already logged in
            console.log('Already logged in');
        } else if (result.status === 0) {
            // Login failed
            console.log('Auto-login failed:', result);
        } else if (result.status === -1) {
            // Deezer not available
            console.log('Deezer not available:', result);
        } else {
            // Unknown status
            console.log('Auto-login failed with unknown status:', result);
        }
        return result;
    } catch (error) {
        console.error('Error during auto-login:', error);
        return null;
    }
}

// Load data when page loads
document.addEventListener('DOMContentLoaded', async function() {
    setHomeGreeting();
    document.addEventListener('visibilitychange', () => { void refreshAppleHomeSectionsIfDue(); });
    globalThis.addEventListener?.('deezspotag:spotify-home-feed-updated', (event) => {
        mergeSpotifySupplementalSections(event?.detail);
    });
    globalThis.addEventListener?.('pageshow', () => { void refreshAppleHomeSectionsIfDue(); });
    // Start home render immediately; avoid blocking first paint on connect/auth checks.
    try {
        await loadHomeData();
    } catch (error) {
        console.error('Home data load failed:', error);
    }
    // Authentication continues independently; the rendered home feed is not fetched twice.
    void checkAutoLogin();
    applySearchSourceState();
    document.body.addEventListener('click', (event) => {
        const channel = event.target.closest('[data-home-channel]');
        if (channel) {
            event.preventDefault();
            openHomeChannel(channel.dataset.homeChannel);
        }
    });
    document.body.addEventListener('click', (event) => {
        const card = event.target.closest('[data-spotify-item]');
        if (!card) {
            return;
        }
        const key = card.dataset.spotifyItem;
        if (!key || !spotifyHomeItemCache.has(key)) {
            return;
        }
        openSpotifyItem(spotifyHomeItemCache.get(key));
    });
    document.body.addEventListener('click', (event) => {
        const trigger = event.target.closest('[data-home-trending-tracklist]');
        if (!trigger) {
            return;
        }
        event.preventDefault();
        event.stopPropagation();
        openHomeTrendingTracklist(trigger);
    });
});
