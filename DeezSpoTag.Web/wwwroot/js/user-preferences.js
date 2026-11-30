/**
 * UserPrefs — thin wrapper that keeps user preferences in sync with the server.
 *
 * Usage (in any JS file, after this script has loaded):
 *   UserPrefs.set('theme', 'purple');          // persists to server + localStorage
 *   UserPrefs.setRaw('theme', 'purple');        // same but value is already a string
 *
 * The server-side hydration in _Layout.cshtml already pre-populates localStorage
 * on every page load, so no changes to localStorage.getItem() calls are needed.
 */
globalThis.UserPrefs = (function () {
    // In-memory copy seeded from the server-rendered blob injected by _Layout.cshtml
    const _data = globalThis.__userPrefsData || {};
    let _saveTimer = null;
    let _dirty = false;
    let _saving = Promise.resolve();

    // Map from localStorage string key → DTO camelCase field name
    const KEY_TO_FIELD = {
        'deezspotag-theme':                     'theme',
        'sidebarCollapsed':                      'sidebarCollapsed',
        'tabs-preference-enabled':               'tabsPreferenceEnabled',
        'deezspotag-disabled-login-platforms':   'disabledLoginPlatforms',
        'pwa-prompt-dismissed':                  'pwaPromptDismissedAt',
        'pwa-installed':                         'pwaInstalledAt',
        'autotag-selected-platforms':            'autoTagSelectedPlatforms',
        'autotag-preferences':                   'autoTagPreferences',
        'autotag-active-profile-id':             'autoTagActiveProfileId',
        'download-destination-folder':           'downloadDestinationFolderId',
        'download-destination-folder-stereo':    'downloadDestinationStereoFolderId',
        'download-destination-folder-atmos':     'downloadDestinationAtmosFolderId',
        'apple-download-notification-mode':      'appleDownloadNotificationMode',
        'deezspotag.quicktag.columns':           'quickTagColumns',
        'deezspotag.quicktag.columnPreset':      'quickTagColumnPreset',
        'deezspotag.quicktag.tagSourceProvider': 'quickTagTagSourceProvider',
        'deezspotag.quicktag.sourceTemplate':    'quickTagSourceTemplate',
        'quicktag_left_col':                     'quickTagPanelLeftWidth',
        'quicktag_right_col':                    'quickTagPanelRightWidth',
        'lrc-editor-merge':                      'lrcEditorMerge',
        'libraryAlbumDestinationFolderId':       'libraryAlbumDestinationFolderId',
        'previewVolume':                         'previewVolume',
        'deezspotag-metadata-updater-targets':   'metadataUpdaterTargets',
        'deezspotag-metadata-updater-source':    'metadataUpdaterSource',
        'deezspotag-metadata-updater-folder':    'metadataUpdaterFolderId',
        'deezspotag-metadata-cache-refresh-interval-days': 'metadataCacheRefreshIntervalDays',
        'deezspotag-metadata-target-update-interval-days': 'metadataTargetUpdateIntervalDays',
        'deezspotag-metadata-deep-refresh-interval-days': 'metadataDeepRefreshIntervalDays',
        'deezspotag-metadata-updater-include-avatar': 'metadataUpdaterIncludeAvatar',
        'deezspotag-metadata-updater-include-background': 'metadataUpdaterIncludeBackground',
        'deezspotag-metadata-updater-include-bio': 'metadataUpdaterIncludeBio',
        'deezspotag-metadata-updater-popular-songs': 'metadataUpdaterIncludePopularSongs',
        'deezspotag-metadata-updater-discography': 'metadataUpdaterIncludeDiscography',
        'deezspotag-metadata-updater-missing-artist-art-only': 'metadataUpdaterMissingArtistArtworkOnly',
        'deezspotag-metadata-updater-ocr-text-art-blocking': 'metadataUpdaterOcrTextArtBlocking',
        'deezspotag-metadata-updater-save-artist-folder-image': 'metadataUpdaterSaveArtistFolderImage',
        'multisource_recent_searches':           'spotiflacRecentSearches'
    };

    function _scheduleSave() {
        _dirty = true;
        clearTimeout(_saveTimer);
        _saveTimer = setTimeout(_flush, 1000);
    }

    async function _flush(useBeacon = false, requireSuccess = false) {
        if (_dirty) {
            const payload = deepClone(_data);
            _dirty = false;
            // Serialize saves so an older request cannot overwrite newer settings. A caller
            // starting a refresh also waits for a save already in flight when nothing is dirty.
            _saving = _saving.catch(() => {}).then(async () => {
                const headers = { 'Content-Type': 'application/json' };
                const token = globalThis.document
                    ?.querySelector('meta[name="deezspotag-csrf-token"]')
                    ?.getAttribute('content');
                if (token) headers.RequestVerificationToken = token;
                const response = await fetch('/api/user-preferences', {
                    method: 'POST', headers, body: JSON.stringify(payload),
                    credentials: 'same-origin', keepalive: useBeacon
                });
                if (!response.ok) throw new Error('Could not save preferences.');
            });
        }
        try {
            await _saving;
            return true;
        } catch (error) {
            logPreferenceWarning('flush preferences', error);
            _dirty = true;
            if (requireSuccess) throw error;
            return false;
        }
    }

    function set(field, value) {
        _data[field] = value;
        _scheduleSave();
    }

    function setTabSelection(storageKey, targetSelector) {
        if (!storageKey) return;
        if (!_data.tabSelections || typeof _data.tabSelections !== 'object') {
            _data.tabSelections = {};
        }

        if (targetSelector) {
            _data.tabSelections[storageKey] = targetSelector;
        } else {
            delete _data.tabSelections[storageKey];
        }

        // A tab choice is tiny and is often the last action before navigating
        // away. The generic debounce can lose it on an immediate navigation,
        // so mark dirty and persist this one straight away.
        _dirty = true;
        void _flush(true);
    }

    /**
     * Convenience wrapper: accept a raw localStorage string value for a known localStorage key,
     * parse it appropriately, and sync to server.
     *
     * @param {string} lsKey   - The localStorage key (e.g. 'deezspotag-theme')
     * @param {string} rawVal  - The raw string value written to localStorage
     */
    function syncFromLocalStorage(lsKey, rawVal) {
        const field = KEY_TO_FIELD[lsKey];
        if (!field) return;

        // Parse the raw localStorage string back to a proper typed value
        let parsed = rawVal;
        if (rawVal === 'true') parsed = true;
        else if (rawVal === 'false') parsed = false;
        else {
            const n = Number(rawVal);
            if (rawVal !== '' && !Number.isNaN(n)) {
                parsed = n;
            } else {
                try {
                    parsed = JSON.parse(rawVal);
                } catch (error) {
                    logPreferenceWarning('parse localStorage payload', error);
                }
            }
        }

        set(field, parsed);
    }

    function drainPendingPreferenceSync() {
        const pending = Array.isArray(globalThis.__deezspotPendingPrefSync)
            ? globalThis.__deezspotPendingPrefSync
            : [];
        if (pending.length === 0) {
            return;
        }

        globalThis.__deezspotPendingPrefSync = [];
        pending.forEach((entry) => {
            if (!entry || typeof entry.key !== 'string' || typeof entry.value !== 'string') {
                return;
            }

            syncFromLocalStorage(entry.key, entry.value);
        });
    }

    drainPendingPreferenceSync();

    return {
        /** Set by DTO field name */
        set: set,
        /** Persist a remembered tab selection keyed by its localStorage key */
        setTabSelection: setTabSelection,
        /** Sync a raw localStorage write to the server */
        syncFromLocalStorage: syncFromLocalStorage,
        /** Flush immediately (useful before page unload) */
        flush: _flush
    };

    function deepClone(value) {
        if (typeof globalThis.structuredClone === 'function') {
            return globalThis.structuredClone(value);
        }

        if (Array.isArray(value)) {
            return value.map((item) => deepClone(item));
        }

        if (value && typeof value === 'object') {
            const clone = {};
            Object.entries(value).forEach(([key, item]) => {
                clone[key] = deepClone(item);
            });
            return clone;
        }

        return value;
    }

    function logPreferenceWarning(action, error) {
        if (globalThis.console && typeof globalThis.console.debug === 'function') {
            globalThis.console.debug(`[UserPrefs] Failed to ${action}.`, error);
        }
    }
})();

globalThis.addEventListener('pagehide', () => {
    globalThis.UserPrefs?.flush(true);
});

globalThis.addEventListener('beforeunload', () => {
    globalThis.UserPrefs?.flush(true);
});

document.addEventListener('visibilitychange', () => {
    if (document.visibilityState === 'hidden') {
        globalThis.UserPrefs?.flush(true);
    }
});
