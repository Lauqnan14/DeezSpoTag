/**
 * DeezSpoTag download client.
 * Owns download enqueue requests, destination selection, and queue toasts.
 * Activities owns download queue rendering, actions, and realtime progress.
 */

globalThis.DeezSpoTag = globalThis.DeezSpoTag || {};

DeezSpoTag.DownloadClient = {
    APPLE_NOTIFICATION_MODE_KEY: 'apple-download-notification-mode',
    DOWNLOAD_SOURCE_SETTING_KEY: 'deezspotag-download-source-updated',
    csrfUnsafeMethods: new Set(['POST', 'PUT', 'PATCH', 'DELETE']),
    // Tracklist/search pages can enqueue downloads, but Activities owns all queue UI.
    queue: {
        isProcessing: false,
        resumeNotified: false
    },
    engineById: {},
    inFlightLockTimeoutMs: 45000,
    inFlightSequence: 0,
    inFlightByUrl: {},
    settings: null,
    settingsPromise: null,
    appleNotifications: {
        mode: 'detailed',
        pendingResults: [],
        timer: null
    },

    // Initialize download functionality
    init() {
        this.activitiesPage = this.isActivitiesPage();
        this.bindEvents();
        this.refreshAppleNotificationMode();
        this.ensureDestinationSelects();
        this.ensureSettingsLoaded();
        this.logger = DeezSpoTag.DownloadLogger || null;
        globalThis.addEventListener('deezspotag:settings-updated', (event) => {
            this.applyUpdatedSettings(event?.detail?.settings || null);
        });
        globalThis.addEventListener('storage', (event) => {
            if (event.key === this.APPLE_NOTIFICATION_MODE_KEY) {
                this.refreshAppleNotificationMode();
            } else if (event.key === this.DOWNLOAD_SOURCE_SETTING_KEY) {
                this.applyUpdatedDownloadSource(event.newValue);
            }
        });
        this.resumePendingQueue();
        console.log('DeezSpoTag download client initialized');
    },
    isActivitiesPage() {
        return /^\/activities(?:\/|$)/i.test(globalThis.location?.pathname || '');
    },
    // Bind download-related events
    bindEvents() {
        document.addEventListener('click', (e) => {
            const trigger = e.target.closest('[data-download-url]');
            if (!trigger) {
                return;
            }

            e.preventDefault();
            const url = trigger.dataset.downloadUrl || '';
            const bitrate = Number(trigger.dataset.bitrate || 0) || 0;
            this.addToQueue(url, bitrate);
        });

        document.addEventListener('submit', (e) => {
            const form = e.target.closest('.download-form');
            if (!form) {
                return;
            }

            e.preventDefault();
            const url = form.querySelector('[name="url"]')?.value || '';
            const bitrate = Number(form.querySelector('[name="bitrate"]')?.value || 0) || 0;
            this.addToQueue(url, bitrate);
        });
    },
    readCsrfRequestToken() {
        const tokenMeta = document.querySelector('meta[name="deezspotag-csrf-token"]');
        const token = tokenMeta?.getAttribute('content');
        return typeof token === 'string' ? token.trim() : '';
    },
    buildCsrfFetchOptions(options) {
        const requestOptions = options ? { ...options } : {};
        const method = String(requestOptions.method || 'GET').toUpperCase();
        if (!this.csrfUnsafeMethods.has(method)) {
            return requestOptions;
        }

        const headers = new Headers(requestOptions.headers || {});
        if (!headers.has('X-CSRF-TOKEN')) {
            const csrfToken = this.readCsrfRequestToken();
            if (csrfToken) {
                headers.set('X-CSRF-TOKEN', csrfToken);
            }
        }

        requestOptions.headers = headers;
        if (!requestOptions.credentials) {
            requestOptions.credentials = 'same-origin';
        }
        return requestOptions;
    },
    apiFetch(resource, options) {
        return globalThis.fetch(resource, this.buildCsrfFetchOptions(options));
    },
    normalizeDestinationContentMode(contentMode) {
        const normalized = String(contentMode || '').trim().toLowerCase();
        switch (normalized) {
            case 'music':
            case 'audio':
            case 'stereo':
            case 'track':
                return 'music';
            case 'atmos':
                return 'atmos';
            case 'video':
            case 'music-video':
            case 'music_videos':
                return 'video';
            case 'podcast':
            case 'show':
            case 'episode':
                return 'podcast';
            default:
                return 'all';
        }
    },
    isFolderEnabled(folder) {
        const value = folder?.enabled;
        const normalized = String(value ?? '').trim().toLowerCase();
        if (!normalized) {
            return true;
        }
        if (typeof value === 'boolean') {
            return value;
        }
        if (typeof value === 'number') {
            return value !== 0;
        }
        return !/^(false|0|no|off|disabled)$/i.test(normalized);
    },
    isFolderAutoTagActivated(folder) {
        const profileId = String(folder?.autoTagProfileId ?? '').trim();
        return profileId.length > 0;
    },
    isDestinationFolderEligible(folder, contentMode = 'all') {
        if (!this.isFolderEnabled(folder)) {
            return false;
        }

        const mode = this.normalizeDestinationContentMode(contentMode);
        if (mode === 'music' || mode === 'all') {
            const desiredQuality = String(folder?.desiredQuality ?? '').trim().toLowerCase();
            const isVideoFolder = desiredQuality === 'video';
            const isPodcastFolder = desiredQuality === 'podcast';
            if (!isVideoFolder && !isPodcastFolder) {
                return this.isFolderAutoTagActivated(folder);
            }
        }

        return true;
    },
    getPreferredDestinationSelect() {
        const selects = Array.from(document.querySelectorAll('.download-destination-select'));
        if (!selects.length) {
            return null;
        }

        const visible = selects.find((select) => {
            if (!(select instanceof HTMLSelectElement)) {
                return false;
            }

            if (select.disabled) {
                return false;
            }

            const style = globalThis.getComputedStyle ? globalThis.getComputedStyle(select) : null;
            if (style && (style.display === 'none' || style.visibility === 'hidden')) {
                return false;
            }

            if (select.closest('[hidden], .d-none, [aria-hidden="true"]')) {
                return false;
            }

            return true;
        });

        return visible || selects[0] || null;
    },
    persistDestinationPreference(storageKey, value) {
        localStorage.setItem(storageKey, value);
        if (!globalThis.UserPrefs || !value) {
            return;
        }

        if (storageKey === 'download-destination-folder-stereo') {
            globalThis.UserPrefs.set('downloadDestinationStereoFolderId', value);
            return;
        }
        if (storageKey === 'download-destination-folder-atmos') {
            globalThis.UserPrefs.set('downloadDestinationAtmosFolderId', value);
            return;
        }
        globalThis.UserPrefs.set('downloadDestinationFolderId', value);
    },
    appendDestinationPlaceholder(select, hasFolders) {
        const placeholder = document.createElement('option');
        placeholder.value = '';
        placeholder.textContent = hasFolders ? 'Select destination folder' : 'No destination folders configured';
        select.appendChild(placeholder);
    },
    appendDestinationFolderOptions(select, folders) {
        folders.forEach((folder) => {
            const option = document.createElement('option');
            option.value = String(folder.id);
            option.textContent = folder.displayName || folder.rootPath || `Folder ${folder.id}`;
            select.appendChild(option);
        });
    },
    getStoredDestinationValue(storageKey) {
        const explicitValue = localStorage.getItem(storageKey);
        if (explicitValue) {
            return explicitValue;
        }

        if (storageKey === 'download-destination-folder') {
            return '';
        }

        return localStorage.getItem('download-destination-folder') || '';
    },
    resolveInitialDestinationValue(select, folders, stored) {
        const hasStoredOption = stored
            && Array.from(select.options || []).some((option) => String(option.value) === String(stored));
        if (hasStoredOption) {
            return String(stored);
        }
        if (folders.length === 1) {
            return String(folders[0].id);
        }
        return '';
    },
    bindDestinationSelectChange(select, storageKey) {
        if (select.dataset.destinationChangeBound === 'true') {
            return;
        }
        select.dataset.destinationChangeBound = 'true';
        select.addEventListener('change', () => {
            const value = select.value || '';
            this.persistDestinationPreference(storageKey, value);
        });
    },
    async configureDestinationSelect(select) {
        const contentMode = this.normalizeDestinationContentMode(select.dataset.destinationContentMode);
        if (select.dataset.destinationLoadedForMode === contentMode) {
            return;
        }

        const folders = await this.loadDestinationFolders(contentMode);
        select.dataset.destinationLoaded = 'true';
        select.dataset.destinationLoadedForMode = contentMode;
        select.innerHTML = '';

        const storageKey = select.dataset.destinationStorageKey || 'download-destination-folder';
        const stored = this.getStoredDestinationValue(storageKey);
        this.appendDestinationPlaceholder(select, folders.length > 0);
        this.appendDestinationFolderOptions(select, folders);

        const selectedValue = this.resolveInitialDestinationValue(select, folders, stored);
        if (selectedValue) {
            select.value = selectedValue;
            this.persistDestinationPreference(storageKey, selectedValue);
        }
        this.bindDestinationSelectChange(select, storageKey);
    },
    async ensureDestinationSelects() {
        const selects = Array.from(document.querySelectorAll('.download-destination-select'));
        if (!selects.length) {
            return;
        }

        await Promise.all(selects.map(async (select) => {
            try {
                await this.configureDestinationSelect(select);
            } catch (error) {
                console.warn('Failed to load destination folders', error);
            }
        }));
    },

    async loadDestinationFolders(contentMode = 'all') {
        const normalizedMode = this.normalizeDestinationContentMode(contentMode);
        this.destinationFoldersByMode = this.destinationFoldersByMode || {};
        if (this.destinationFoldersByMode[normalizedMode]) {
            return this.destinationFoldersByMode[normalizedMode];
        }

        try {
            const params = new URLSearchParams();
            params.set('downloadOnly', 'true');
            if (normalizedMode !== 'all') {
                params.set('contentType', normalizedMode);
            }
            const response = await this.apiFetch(`/api/library/folders?${params.toString()}`);
            if (!response.ok) {
                throw new Error(`Failed to load folders (${response.status})`);
            }
            const folders = await response.json();
            this.destinationFoldersByMode[normalizedMode] = Array.isArray(folders)
                ? folders.filter((folder) => this.isDestinationFolderEligible(folder, normalizedMode))
                : [];
        } catch (error) {
            console.warn('Failed to load destination folders', error);
            this.destinationFoldersByMode[normalizedMode] = [];
        }

        return this.destinationFoldersByMode[normalizedMode];
    },
    async ensureSettingsLoaded() {
        if (this.settings) {
            return this.settings;
        }
        if (this.settingsPromise) {
            return this.settingsPromise;
        }

        this.settingsPromise = (async () => {
            try {
                const shared = globalThis.DeezSpoTagSharedSettings?.get?.();
                const payload = shared
                    ? await shared
                    : await (await this.apiFetch('/api/settings')).json();
                this.settings = payload?.settings || payload?.settings?.settings || payload || null;
                return this.settings;
            } catch (error) {
                console.warn('Failed to load settings', error);
                this.settings = null;
                return null;
            }
        })();

        return this.settingsPromise;
    },
    applyUpdatedSettings(settings) {
        const nextSettings = settings && typeof settings === 'object'
            ? this.cloneSettingsPayload(settings)
            : null;
        this.settings = nextSettings;
        this.settingsPromise = nextSettings
            ? Promise.resolve(nextSettings)
            : null;
        this.refreshAppleNotificationMode();
    },
    applyUpdatedDownloadSource(serialized) {
        let payload = null;
        try {
            payload = serialized ? JSON.parse(serialized) : null;
        } catch {
            payload = null;
        }

        const service = String(payload?.service || '').trim().toLowerCase();
        if (!service) {
            this.settings = null;
            this.settingsPromise = null;
            return;
        }

        const nextSettings = this.settings && typeof this.settings === 'object'
            ? this.cloneSettingsPayload(this.settings)
            : {};
        nextSettings.service = service;
        this.settings = nextSettings;
        this.settingsPromise = Promise.resolve(nextSettings);
    },
    cloneSettingsPayload(value) {
        if (typeof structuredClone === 'function') {
            return structuredClone(value);
        }
        if (Array.isArray(value)) {
            return value.map((entry) => this.cloneSettingsPayload(entry));
        }
        if (value && typeof value === 'object') {
            return Object.fromEntries(
                Object.entries(value).map(([key, entry]) => [key, this.cloneSettingsPayload(entry)])
            );
        }
        return value;
    },
    normalizeAppleNotificationMode(mode) {
        const normalized = String(mode || '').trim().toLowerCase();
        if (normalized === 'off' || normalized === 'merged' || normalized === 'detailed') {
            return normalized;
        }
        return 'detailed';
    },
    refreshAppleNotificationMode() {
        const stored = localStorage.getItem(this.APPLE_NOTIFICATION_MODE_KEY);
        const nextMode = this.normalizeAppleNotificationMode(stored);
        if (this.appleNotifications.mode === 'merged' && nextMode !== 'merged') {
            this.flushAppleNotificationSummary();
        }
        this.appleNotifications.mode = nextMode;
    },
    getAppleNotificationMode() {
        return this.normalizeAppleNotificationMode(this.appleNotifications.mode);
    },
    isAppleNotificationContext(context = {}) {
        const haystack = [
            context.engine,
            context.linkType,
            context.queueType,
            context.logLabel,
            context.url,
            context.sourceService
        ].map((value) => String(value || '').toLowerCase()).join(' ');
        return haystack.includes('apple') || this.isAppleUrl(context.url);
    },
    // Apple's off/merged/detailed preference only gates *when* the shared message is shown. The
    // words, counts and severity always come from the shared queue-outcome contract below.
    notifyAppleAware(kind, message, type = 'info', context = {}) {
        if (!this.isAppleNotificationContext(context)) {
            this.showNotification(message, type, context.options);
            return;
        }

        const mode = this.getAppleNotificationMode();
        if (mode === 'off') {
            return;
        }
        if (mode === 'merged') {
            this.queueAppleOutcome(context.outcome || this.normalizeQueueOutcome({ message }));
            return;
        }

        if (this.getAppleNotificationMode() === 'detailed') {
            this.showNotification(message, type, context.options);
        }
    },
    queueAppleOutcome(outcome) {
        const pending = this.appleNotifications;
        pending.pendingResults.push(outcome);
        if (pending.timer) {
            return;
        }
        pending.timer = setTimeout(() => {
            this.flushAppleNotificationSummary();
        }, 1500);
    },
    flushAppleNotificationSummary() {
        const pending = this.appleNotifications;
        if (pending.timer) {
            clearTimeout(pending.timer);
            pending.timer = null;
        }
        if (!Array.isArray(pending.pendingResults) || pending.pendingResults.length === 0) {
            return;
        }
        const results = pending.pendingResults.slice();
        pending.pendingResults = [];
        this.presentQueueResults(results, { bypassAppleGate: true });
    },

    resolveSingleCandidateDestinationId(select) {
        if (!select) {
            return null;
        }

        // One folder for this kind of download means one answer, so use it rather than asking the
        // user to pick. Several folders still prompt, because that choice is genuinely theirs.
        const candidates = Array.from(select.options || [])
            .filter((option) => String(option.value || '').trim());
        if (candidates.length !== 1) {
            return null;
        }

        const only = String(candidates[0].value).trim();
        select.value = only;
        return /^\d+$/.test(only) ? Number(only) : only;
    },
    getDestinationFolderId(requireSelection = false) {
        const select = this.getPreferredDestinationSelect();
        if (!select) {
            return null;
        }

        let value = (select.value || '').trim();
        if (!value) {
            value = this.resolveSingleCandidateDestinationId(select);
        }

        if (value === null && requireSelection) {
            this.showNotification('Select a destination folder before downloading.', 'warning');
            return null;
        }

        if (value === null || value === '') {
            return null;
        }

        return /^\d+$/.test(value) ? Number(value) : value;
    },

    getAtmosDestinationFolderId() {
        const raw = this.settings?.multiQuality?.secondaryDestinationFolderId;
        if (raw === null || raw === undefined) {
            return null;
        }

        const value = String(raw).trim();
        if (!value) {
            return null;
        }

        return value;
    },

    async preloadAtmosDestinationFolder(shouldApply = false) {
        if (!shouldApply) {
            return null;
        }

        await this.ensureSettingsLoaded();
        const atmosFolderId = this.getAtmosDestinationFolderId();
        if (atmosFolderId === null || atmosFolderId === undefined || atmosFolderId === '') {
            return null;
        }

        await this.ensureDestinationSelects();
        const selects = Array.from(document.querySelectorAll('.download-destination-select'));
        if (!selects.length) {
            return null;
        }

        const targetValue = String(atmosFolderId);
        let applied = false;
        selects.forEach((select) => {
            const hasOption = Array.from(select.options || []).some((option) => String(option.value) === targetValue);
            if (!hasOption) {
                return;
            }

            select.value = targetValue;
            applied = true;
        });

        if (!applied) {
            return null;
        }

        localStorage.setItem('download-destination-folder', targetValue);
        if (globalThis.UserPrefs) globalThis.UserPrefs.set('downloadDestinationFolderId', targetValue);
        return atmosFolderId;
    },
    clearPendingDownload(url, bitrate, destinationFolderId, options) {
        if (!options?.skipPending) {
            this.removePendingQueueItem({ url, bitrate, destinationFolderId });
        }
    },
    handleAlreadyQueuedApiError(response, apiError, {
        url,
        bitrate,
        destinationFolderId,
        options,
        message = 'Item already queued',
        notificationType = 'warning',
        linkType = '',
        returnsSuccess = true
    }) {
        if (response.status !== 400 || !apiError?.alreadyQueued) {
            return null;
        }

        const resolvedMessage = apiError.message || message;
        if (!options?.silent) {
            this.presentSingleOutcome({ alreadyQueued: true, message: resolvedMessage }, { linkType });
        }
        this.logDownloadEvent('info', resolvedMessage);
        this.clearPendingDownload(url, bitrate, destinationFolderId, options);
        const reasonCodes = this.collectReasonCodes({ reasonCodes: apiError?.reasonCodes, reasonCode: apiError?.reasonCode, skippedReasons: apiError?.skippedReasons });
        return returnsSuccess
            ? { success: true, alreadyQueued: true, errorMessage: resolvedMessage, linkType, reasonCodes }
            : { success: false, alreadyQueued: true, errorMessage: resolvedMessage, linkType, reasonCodes };
    },
    handleAlreadyQueuedResult(result, {
        url,
        bitrate,
        destinationFolderId,
        options,
        message = 'Item already queued',
        notificationType = 'warning',
        linkType = ''
    }) {
        if (!result?.alreadyQueued) {
            return null;
        }

        const resolvedMessage = result.message || message;
        if (!options?.silent) {
            this.presentSingleOutcome({ alreadyQueued: true, message: resolvedMessage }, { linkType });
        }
        this.logDownloadEvent('info', resolvedMessage);
        this.clearPendingDownload(url, bitrate, destinationFolderId, options);
        const reasonCodes = this.collectReasonCodes(result);
        return { success: true, alreadyQueued: true, linkType, reasonCodes };
    },
    handleQueuedResult(result, {
        url,
        bitrate,
        destinationFolderId,
        options,
        queueType,
        engine,
        linkType,
        logLabel
    }) {
        if (!Array.isArray(result?.queued) || result.queued.length === 0) {
            return null;
        }

        if (!options?.silent) {
            this.presentSingleOutcome(result, { engine, queueType, linkType, logLabel });
        }
        this.logDownloadEvent('success', `added to queue (${logLabel})`);
        this.clearPendingDownload(url, bitrate, destinationFolderId, options);
        return {
            ...result,
            success: true,
            downloadId: result.queued[0],
            downloadIds: result.queued,
            queuedCount: result.queued.length,
            skippedCount: Number.isFinite(result?.skipped) ? Math.max(result.skipped, 0) : 0,
            reasonCodes: this.collectReasonCodes(result),
            linkType
        };
    },
    handleDeferredResult(result, {
        url,
        bitrate,
        destinationFolderId,
        options,
        linkType,
        logMessage = 'awaiting background intent resolution'
    }) {
        if (!result?.deferred || result.downloadId
            || (Array.isArray(result.downloadIds) && result.downloadIds.length > 0)
            || (Array.isArray(result.queued) && result.queued.length > 0)) {
            return null;
        }

        const deferredCount = Number.isFinite(result.deferredCount) ? result.deferredCount : 1;
        const deferredOutcome = { ...result, deferred: true, deferredCount };
        const parsedUrl = this.tryParseAbsoluteUrl(url);
        if (parsedUrl && this.hostMatches(parsedUrl.hostname, ['youtube.com', 'youtu.be'])) {
            if (!options?.silent) {
                this.presentQueueResults([deferredOutcome], { bypassAppleGate: true, url });
            }
        } else {
            if (!options?.silent) this.presentSingleOutcome(deferredOutcome, { url, linkType });
        }
        this.logDownloadEvent('info', logMessage);
        this.clearPendingDownload(url, bitrate, destinationFolderId, options);
        return { ...deferredOutcome, success: false, linkType };
    },
    async enqueueStandardDownloadRequest({
        endpoint,
        body,
        url,
        bitrate,
        destinationFolderId,
        options,
        linkType,
        queueType,
        engine,
        logLabel,
        alreadyQueuedReturnsSuccess = false
    }) {
        const response = await this.apiFetch(endpoint, {
            method: 'POST',
            headers: {
                'Content-Type': 'application/json',
            },
            keepalive: true,
            body: JSON.stringify(body)
        });

        if (!response.ok) {
            const apiError = await this.buildApiError(response);
            const alreadyQueuedError = this.handleAlreadyQueuedApiError(response, apiError, {
                url,
                bitrate,
                destinationFolderId,
                options,
                linkType,
                returnsSuccess: alreadyQueuedReturnsSuccess
            });
            if (alreadyQueuedError) {
                return alreadyQueuedError;
            }
            throw apiError;
        }

        const result = await response.json();
        const alreadyQueuedResult = this.handleAlreadyQueuedResult(result, {
            url,
            bitrate,
            destinationFolderId,
            options,
            linkType
        });
        if (alreadyQueuedResult) {
            return alreadyQueuedResult;
        }

        const queuedResult = this.handleQueuedResult(result, {
            url,
            bitrate,
            destinationFolderId,
            options,
            queueType,
            engine,
            linkType,
            logLabel
        });
        if (queuedResult) {
            return queuedResult;
        }

        throw this.buildResultError(result, 'Failed to add to queue');
    },

    createQueueNotifier(options = {}, url = '') {
        const appleContext = {
            url,
            engine: options?.metadata?.sourceService || '',
            sourceService: options?.metadata?.sourceService || '',
            logLabel: url
        };
        return {
            // Every notification, including skip/error ones, goes through the shared contract with
            // the actual result. Merged Apple mode then aggregates real outcomes, never message text.
            notify: (message, type = 'info', notificationOptions = {}, raw = null) => {
                if (options?.silent) {
                    return;
                }
                const source = raw && typeof raw === 'object'
                    ? raw
                    : {
                        ...(type === 'warning' ? { skipped: 1 } : { failed: 1 }),
                        message,
                        reasonCodes: notificationOptions?.reasonCodes || []
                    };
                this.presentQueueResults([source], appleContext);
            },
            notifyQueue: (message, type = 'success', raw = null) => {
                if (options?.silent) {
                    return;
                }
                this.presentQueueResults([raw && typeof raw === 'object' ? raw : {}], appleContext);
            }
        };
    },
    cleanupStaleInFlightLocks() {
        const now = Date.now();
        const timeoutMs = Number(this.inFlightLockTimeoutMs) || 45000;
        Object.keys(this.inFlightByUrl || {}).forEach((url) => {
            const lock = this.inFlightByUrl[url];
            const startedAt = Number(lock?.startedAt || 0);
            if (!startedAt || (now - startedAt) > timeoutMs) {
                delete this.inFlightByUrl[url];
            }
        });
    },
    getActiveInFlightLock(normalizedUrl) {
        this.cleanupStaleInFlightLocks();
        const lock = this.inFlightByUrl[normalizedUrl];
        return lock && typeof lock === 'object' ? lock : null;
    },
    acquireInFlightLock(normalizedUrl, destinationId) {
        const lockId = `${Date.now()}-${++this.inFlightSequence}`;
        this.inFlightByUrl[normalizedUrl] = {
            id: lockId,
            startedAt: Date.now(),
            destinationId: destinationId ?? null
        };
        return lockId;
    },
    releaseInFlightLock(normalizedUrl, lockId) {
        const activeLock = this.inFlightByUrl[normalizedUrl];
        if (!activeLock) {
            return;
        }
        if (lockId && activeLock.id && activeLock.id !== lockId) {
            return;
        }
        delete this.inFlightByUrl[normalizedUrl];
    },
    validateQueueInput(url, normalizedUrl, destinationFolderId, destinationId) {
        if (!url) {
            const errorMessage = 'Please provide a valid URL';
            this.showNotification(errorMessage, 'error');
            return { success: false, errorMessage };
        }
        const activeLock = this.getActiveInFlightLock(normalizedUrl);
        if (activeLock) {
            const errorMessage = 'Download already queued or in progress';
            this.showNotification(errorMessage, 'warning');
            this.logDownloadEvent('info', errorMessage);
            return { success: false, errorMessage };
        }
        if (destinationFolderId === null && destinationId === null && document.querySelector('.download-destination-select')) {
            return { success: false, errorMessage: 'Destination folder required' };
        }
        return null;
    },
    addPendingQueueIfNeeded(url, bitrate, destinationId, options = {}) {
        if (!options.skipPending && !options.pendingPrequeued) {
            this.addPendingQueueItem({
                url,
                bitrate,
                destinationFolderId: destinationId,
                metadata: options?.metadata
            });
        }
    },
    removePendingQueueIfNeeded(url, bitrate, destinationId, options = {}) {
        if (!options.skipPending) {
            this.removePendingQueueItem({ url, bitrate, destinationFolderId: destinationId });
        }
    },
    buildIntentContext(options = {}) {
        const allowQualityUpgrade = options?.allowQualityUpgrade === true
            || options?.metadata?.allowQualityUpgrade === true;
        const preferredEngine = this.getPreferredEngineFromUi();
        const preferredQuality = this.getPreferredQualityForEngine(preferredEngine);
        return {
            allowQualityUpgrade,
            preferredEngine,
            preferredQuality,
            shouldUseIntentRouting: (sourceService) => {
                if (options?.metadata?.downloadOrigin === 'shazam') return true;
                const configured = String(preferredEngine || '').trim().toLowerCase();
                if (!configured) return false;
                if (configured === 'auto') return true;
                return configured !== String(sourceService || '').trim().toLowerCase();
            }
        };
    },
    async enqueueIntentWithPreference({ sourceService, sourceUrl, isrc, url, bitrate, destinationId, options, intentContext, notify, notifyQueue, resolveImmediately = true, soulseek = null }) {
        const metadata = options?.metadata && typeof options.metadata === 'object'
            ? options.metadata
            : null;
        const metadataContentType = String(metadata?.contentType || '').trim().toLowerCase();
        const metadataQuality = String(metadata?.quality || '').trim();
        const intentQuality = metadataQuality
            || (sourceService === 'tidal' && metadataContentType === 'atmos'
                ? 'DOLBY_ATMOS'
                : intentContext.preferredQuality || undefined);
        const response = await this.apiFetch('/api/download/intent', {
            method: 'POST',
            headers: {
                'Content-Type': 'application/json',
            },
            keepalive: true,
            body: JSON.stringify({
                resolveImmediately,
                intents: [{
                    sourceService,
                    downloadOrigin: metadata?.downloadOrigin === 'shazam' ? 'shazam' : undefined,
                    sourceUrl: sourceUrl || undefined,
                    isrc: isrc || metadata?.isrc || undefined,
                    tidalId: metadata?.tidalId || undefined,
                    qobuzId: metadata?.qobuzId || undefined,
                    amazonId: metadata?.amazonId || undefined,

                    // SoundCloud identity from a pasted set row. Carried so the engine downloads that exact
                    // permalink instead of searching for the track again.
                    soundcloudId: metadata?.soundcloudId || undefined,
                    soundcloudUrl: metadata?.soundcloudUrl || undefined,
                    preferredEngine: intentContext.preferredEngine || undefined,
                    quality: intentQuality,
                    contentType: metadataContentType || undefined,
                    hasAtmos: metadata?.hasAtmos === true || metadata?.hasAtmos === 'true',
                    title: metadata?.title || undefined,
                    artist: metadata?.artist || undefined,
                    album: metadata?.album || undefined,
                    albumArtist: metadata?.albumArtist || undefined,
                    cover: metadata?.cover || undefined,

                    // The artwork already on screen. Deliberately separate from cover, which is the tagging
                    // pipeline's prefetch source: this one is for the queue entry only.
                    displayCoverUrl: metadata?.displayCoverUrl || undefined,
                    durationMs: Number(metadata?.durationMs || 0) || undefined,
                    position: Number(metadata?.position || 0) || undefined,
                    trackNumber: Number(metadata?.trackNumber || 0) || undefined,
                    trackTotal: Number(metadata?.trackTotal || 0) || undefined,
                    discNumber: Number(metadata?.discNumber || 0) || undefined,
                    discTotal: Number(metadata?.discTotal || 0) || undefined,
                    allowQualityUpgrade: intentContext.allowQualityUpgrade,

                    // The peer file the reader chose in the Soulseek tab. Sent only when there is one: with
                    // these the item fetches that exact file instead of searching again for the track, and
                    // without them the engine searches for itself, which is what every other source does.
                    soulseekUsername: soulseek?.username || undefined,
                    soulseekRemotePath: soulseek?.remotePath || undefined,
                    soulseekRemoteSizeBytes: Number(soulseek?.remoteSizeBytes || 0) || undefined
                }],
                destinationFolderId: destinationId
            })
        });

        if (!response.ok) {
            throw await this.buildApiError(response);
        }

        const result = await response.json();
        if (Array.isArray(result.queued) && result.queued.length > 0) {
            if (!options?.silent) {
                this.presentSingleOutcome(result, {
                    url,
                    engine: sourceService,
                    sourceService,
                    linkType: result.engine || intentContext.preferredEngine || sourceService
                });
            }
            const resolvedEngine = this.resolveEngine(result.engine, sourceService);
            this.logDownloadEvent('success', `added to queue (${resolvedEngine || 'intent'})`);
            this.removePendingQueueIfNeeded(url, bitrate, destinationId, options);
            return {
                ...result,
                success: true,
                downloadId: result.queued[0],
                downloadIds: result.queued,
                queuedCount: result.queued.length,
                skippedCount: Number.isFinite(result?.skipped) ? Math.max(result.skipped, 0) : 0,
                reasonCodes: this.collectReasonCodes(result),
                deferredCount: Number.isFinite(result?.deferredCount) ? Math.max(result.deferredCount, 0) : 0,
                linkType: result.engine || intentContext.preferredEngine || sourceService
            };
        }

        const deferredResult = this.handleDeferredResult(result, {
            url, bitrate, destinationFolderId: destinationId, options,
            linkType: result.engine || intentContext.preferredEngine || sourceService
        });
        if (deferredResult) return deferredResult;

        const reasonCodes = this.getReasonCodes(result);
        const message = this.resolveApiMessage(result, 'Item was not queued.');
        if (this.isSkipReason(reasonCodes, message)) {
            const skipDetail = this.resolveSkipToastMessage(reasonCodes, message);
            notify(skipDetail, 'warning', {}, { ...result, skipDetail });
            this.logDownloadEvent('info', message);
            this.removePendingQueueIfNeeded(url, bitrate, destinationId, options);
            return {
                success: false,
                skipped: true,
                skipCategory: this.classifySkipReason(reasonCodes, message),
                errorMessage: message,
                reasonCodes,
                linkType: result.engine || intentContext.preferredEngine || sourceService
            };
        }

        throw this.buildResultError(result, 'Failed to add to queue');
    },
    async tryHandleQobuzIsrcDownload(context) {
        const qobuzIsrc = this.extractIsrcToken(context.url);
        if (!qobuzIsrc) {
            return null;
        }
        if (context.intentContext.shouldUseIntentRouting('qobuz')) {
            return this.enqueueIntentWithPreference({
                sourceService: 'qobuz',
                sourceUrl: '',
                isrc: qobuzIsrc,
                ...context
            });
        }
        return this.enqueueStandardDownloadRequest({
            endpoint: '/api/qobuz/download',
            body: {
                tracks: [{ isrc: qobuzIsrc }],
                destinationFolderId: context.destinationId,
                quality: context.intentContext.preferredQuality || this.settings?.qobuzQuality || '27'
            },
            url: context.url,
            bitrate: context.bitrate,
            destinationFolderId: context.destinationId,
            options: context.options,
            linkType: 'qobuz',
            queueType: 'qobuz',
            engine: 'qobuz',
            logLabel: 'qobuz isrc',
            alreadyQueuedReturnsSuccess: false
        });
    },
    async tryHandleSimpleServiceDownload(context, {
        service,
        endpoint,
        logLabel,
        urlPredicate,
        buildBody
    }) {
        if (!urlPredicate.call(this, context.url)) {
            return null;
        }
        if (context.intentContext.shouldUseIntentRouting(service)) {
            return this.enqueueIntentWithPreference({
                sourceService: service,
                sourceUrl: context.url,
                ...context
            });
        }
        return this.enqueueStandardDownloadRequest({
            endpoint,
            body: buildBody.call(this, context),
            url: context.url,
            bitrate: context.bitrate,
            destinationFolderId: context.destinationId,
            options: context.options,
            linkType: service,
            queueType: service,
            engine: service,
            logLabel,
            alreadyQueuedReturnsSuccess: false
        });
    },
    async tryHandleAmazonDownload(context) {
        return this.tryHandleSimpleServiceDownload(context, {
            service: 'amazon',
            endpoint: '/api/amazon/download',
            logLabel: 'amazon',
            urlPredicate: this.isAmazonUrl,
            buildBody: (ctx) => ({
                tracks: [{ sourceUrl: ctx.url }],
                destinationFolderId: ctx.destinationId,
                quality: ctx.intentContext.preferredQuality || 'ULTRA_HD_FLAC'
            })
        });
    },
    async tryHandleQobuzDownload(context) {
        if (!this.isQobuzUrl(context.url)) {
            return null;
        }
        if (context.intentContext.shouldUseIntentRouting('qobuz')) {
            return this.enqueueIntentWithPreference({
                sourceService: 'qobuz',
                sourceUrl: context.url,
                ...context
            });
        }
        return this.enqueueStandardDownloadRequest({
            endpoint: '/api/qobuz/download',
            body: {
                tracks: [{ sourceUrl: context.url }],
                destinationFolderId: context.destinationId,
                quality: context.intentContext.preferredQuality || this.settings?.qobuzQuality || '27'
            },
            url: context.url,
            bitrate: context.bitrate,
            destinationFolderId: context.destinationId,
            options: context.options,
            linkType: 'qobuz',
            queueType: 'qobuz',
            engine: 'qobuz',
            logLabel: 'qobuz',
            alreadyQueuedReturnsSuccess: false
        });
    },
    async tryHandleTidalDownload(context) {
        return this.tryHandleSimpleServiceDownload(context, {
            service: 'tidal',
            endpoint: '/api/tidal/download',
            logLabel: 'tidal',
            urlPredicate: this.isTidalUrl,
            buildBody: (ctx) => ({
                tracks: [{
                    sourceUrl: ctx.url,
                    tidalId: ctx.options?.metadata?.tidalId || this.extractInternalTidalTrackId(ctx.url) || undefined,
                    spotifyId: ctx.options?.metadata?.spotifyId || undefined,
                    appleId: ctx.options?.metadata?.appleId || undefined,
                    isrc: ctx.options?.metadata?.isrc || undefined,
                    title: ctx.options?.metadata?.title || undefined,
                    artist: ctx.options?.metadata?.artist || undefined,
                    album: ctx.options?.metadata?.album || undefined,
                    albumArtist: ctx.options?.metadata?.albumArtist || undefined,
                    cover: ctx.options?.metadata?.cover || undefined,
                    durationMs: Number(ctx.options?.metadata?.durationMs || 0) || undefined,
                    position: Number(ctx.options?.metadata?.position || 0) || undefined,
                    trackNumber: Number(ctx.options?.metadata?.trackNumber || 0) || undefined
                }],
                destinationFolderId: ctx.destinationId
            })
        });
    },
    buildAppleTrackPayload(options = {}) {
        const metadata = options?.metadata && typeof options.metadata === 'object'
            ? { ...options.metadata }
            : null;
        const hasAtmos = metadata?.hasAtmos === true || metadata?.hasAtmos === 'true';
        if (metadata) {
            metadata.hasAtmos = Boolean(hasAtmos);
        }
        const trackPayload = { appleUrl: options.url };
        if (metadata) {
            trackPayload.metadata = metadata;
        }
        return { trackPayload, metadata, hasAtmos };
    },
    isAppleVideoDownload(url, metadata) {
        return this.isAppleVideoUrl(url)
            || metadata?.isVideo === true
            || ['music-video', 'music-videos', 'video'].includes(String(metadata?.collectionType || '').toLowerCase())
            || String(metadata?.contentType || '').toLowerCase() === 'video';
    },
    async enqueueAppleVideoDownload({
        trackPayload,
        url,
        bitrate,
        destinationId,
        secondaryDestinationFolderId,
        options,
        allowQualityUpgrade
    }) {
        const response = await this.apiFetch('/api/apple/videos/download', {
            method: 'POST',
            headers: {
                'Content-Type': 'application/json',
            },
            keepalive: true,
            body: JSON.stringify({
                tracks: [trackPayload],
                destinationFolderId: destinationId,
                secondaryDestinationFolderId,
                allowQualityUpgrade
            })
        });

        if (!response.ok) {
            const apiError = await this.buildApiError(response);
            const alreadyQueuedError = this.handleAlreadyQueuedApiError(response, apiError, {
                url,
                bitrate,
                destinationFolderId: destinationId,
                options,
                notificationType: 'warning',
                linkType: 'apple-video'
            });
            if (alreadyQueuedError) return alreadyQueuedError;
            throw apiError;
        }

        const result = await response.json();
        const alreadyQueuedResult = this.handleAlreadyQueuedResult(result, {
            url,
            bitrate,
            destinationFolderId: destinationId,
            options,
            notificationType: 'warning',
            linkType: 'apple-video'
        });
        if (alreadyQueuedResult) return alreadyQueuedResult;

        const queuedResult = this.handleQueuedResult(result, {
            url,
            bitrate,
            destinationFolderId: destinationId,
            options,
            queueType: 'apple-video',
            engine: 'apple',
            linkType: 'apple-video',
            logLabel: 'apple-video'
        });
        if (queuedResult) return queuedResult;
        throw this.buildResultError(result, 'Failed to add to queue');
    },
    resolveAppleIntentQuality(metadata, preferredQuality) {
        const requestedContentType = String(metadata?.contentType || '').trim().toLowerCase();
        const normalizedPreferredQuality = String(preferredQuality || '').trim().toLowerCase();
        let intentQuality = preferredQuality || undefined;
        if (requestedContentType === 'atmos') {
            intentQuality = 'atmos';
        } else if (requestedContentType === 'stereo' && normalizedPreferredQuality.includes('atmos')) {
            intentQuality = undefined;
        }
        return {
            requestedContentType,
            intentQuality
        };
    },
    buildAppleIntentPayload({
        url,
        metadata,
        hasAtmos,
        intentContext,
        destinationId,
        secondaryDestinationFolderId
    }) {
        const { requestedContentType, intentQuality } = this.resolveAppleIntentQuality(
            metadata,
            intentContext.preferredQuality
        );
        return {
            resolveImmediately: true,
            intents: [{
                sourceService: 'apple',
                sourceUrl: url,
                preferredEngine: intentContext.preferredEngine || undefined,
                quality: intentQuality,
                contentType: requestedContentType || undefined,
                hasAtmos: Boolean(hasAtmos),
                title: metadata?.title || undefined,
                artist: metadata?.artist || undefined,
                album: metadata?.album || undefined,
                albumArtist: metadata?.albumArtist || undefined,
                isrc: metadata?.isrc || undefined,
                cover: metadata?.cover || undefined,
                durationMs: Number(metadata?.durationMs || 0) || undefined,
                position: Number(metadata?.position || 0) || undefined,
                trackNumber: Number(metadata?.trackNumber || 0) || undefined,
                allowQualityUpgrade: intentContext.allowQualityUpgrade
            }],
            destinationFolderId: destinationId,
            secondaryDestinationFolderId
        };
    },
    async postDownloadIntent(payload) {
        const response = await this.apiFetch('/api/download/intent', {
            method: 'POST',
            headers: {
                'Content-Type': 'application/json',
            },
            keepalive: true,
            body: JSON.stringify(payload)
        });
        if (!response.ok) {
            throw await this.buildApiError(response);
        }
        return response.json();
    },
    handleIntentTerminalResult(result, context, linkType, failureMessage) {
        const reasonCodes = this.getReasonCodes(result);
        const message = this.resolveApiMessage(result, 'Item was not queued.');
        if (!this.isSkipReason(reasonCodes, message)) {
            throw this.buildResultError(result, failureMessage);
        }

        const resolvedMessage = this.resolveSkipToastMessage(reasonCodes, message);
        context.notify(resolvedMessage, 'warning', {}, { ...result, skipDetail: resolvedMessage });
        this.logDownloadEvent('info', message);
        this.removePendingQueueIfNeeded(context.url, context.bitrate, context.destinationId, context.options);
        return {
            success: false,
            skipped: true,
            skipCategory: this.classifySkipReason(reasonCodes, message),
            errorMessage: message,
            reasonCodes,
            linkType
        };
    },
    handleAppleIntentResult(result, context, metadata) {
        const resolvedEngine = this.resolveEngine(result.engine, metadata?.sourceService || 'apple');
        const preferredLinkType = result.engine || context.intentContext.preferredEngine || 'apple';
        const queuedResult = this.handleQueuedResult(result, {
            url: context.url,
            bitrate: context.bitrate,
            destinationFolderId: context.destinationId,
            options: context.options,
            queueType: resolvedEngine || 'apple',
            engine: resolvedEngine || '',
            linkType: preferredLinkType,
            logLabel: resolvedEngine || 'intent'
        });
        if (queuedResult) return queuedResult;

        const deferredResult = this.handleDeferredResult(result, {
            url: context.url,
            bitrate: context.bitrate,
            destinationFolderId: context.destinationId,
            options: context.options,
            linkType: preferredLinkType
        });
        if (deferredResult) return deferredResult;

        return this.handleIntentTerminalResult(result, context, preferredLinkType, 'Failed to add to queue');
    },
    async tryHandleAppleDownload(context) {
        if (!this.isAppleUrl(context.url)) {
            return null;
        }

        const { trackPayload, metadata, hasAtmos } = this.buildAppleTrackPayload({
            url: context.url,
            metadata: context.options?.metadata
        });
        const isVideo = this.isAppleVideoDownload(context.url, metadata);
        const secondaryDestinationFolderId = context.options?.secondaryDestinationFolderId ?? null;

        if (isVideo) {
            return this.enqueueAppleVideoDownload({
                trackPayload,
                url: context.url,
                bitrate: context.bitrate,
                destinationId: context.destinationId,
                secondaryDestinationFolderId,
                options: context.options,
                allowQualityUpgrade: context.intentContext.allowQualityUpgrade
            });
        }

        const intentPayload = this.buildAppleIntentPayload({
            url: context.url,
            metadata,
            hasAtmos,
            intentContext: context.intentContext,
            destinationId: context.destinationId,
            secondaryDestinationFolderId
        });
        const result = await this.postDownloadIntent(intentPayload);
        return this.handleAppleIntentResult(result, context, metadata);
    },
    buildDeezerMetadata(context) {
        const deezerMetadata = context.options?.metadata && typeof context.options.metadata === 'object'
            ? { ...context.options.metadata }
            : {};
        if (context.intentContext.allowQualityUpgrade) {
            deezerMetadata.allowQualityUpgrade = true;
        }
        if (!deezerMetadata.preferredEngine && context.intentContext.preferredEngine) {
            deezerMetadata.preferredEngine = context.intentContext.preferredEngine;
        }
        if (!deezerMetadata.quality && context.intentContext.preferredQuality) {
            deezerMetadata.quality = context.intentContext.preferredQuality;
        }
        return deezerMetadata;
    },
    async postDeezerAddWithSettings({ url, bitrate, destinationId, metadata }) {
        return this.apiFetch('/api/deezer/download/add-with-settings', {
            method: 'POST',
            headers: {
                'Content-Type': 'application/json',
            },
            keepalive: true,
            body: JSON.stringify({
                url,
                bitrate,
                userId: this.getCurrentUserId(),
                destinationFolderId: destinationId,
                metadata: Object.keys(metadata).length > 0
                    ? metadata
                    : undefined
            })
        });
    },
    async handleDeezerApiError(response, context) {
        const apiError = await this.buildApiError(response);
        const alreadyQueuedError = this.handleAlreadyQueuedApiError(response, apiError, {
            url: context.url,
            bitrate: context.bitrate,
            destinationFolderId: context.destinationId,
            options: context.options,
            returnsSuccess: false
        });
        if (alreadyQueuedError) return alreadyQueuedError;
        throw apiError;
    },
    handleDeezerCompletedResult(result, context) {
        const hasIds = result.downloadId || (Array.isArray(result.downloadIds) && result.downloadIds.length > 0);
        if (!hasIds) {
            return null;
        }

        this.logDownloadEvent('success', `added to queue (${result.linkType || 'download'})`);
        if (!context.options?.silent) {
            this.presentSingleOutcome(result, {
                url: context.url,
                linkType: result.linkType || 'deezer'
            });
        }
        this.removePendingQueueIfNeeded(context.url, context.bitrate, context.destinationId, context.options);
        return {
            ...result,
            success: true,
            downloadId: result.downloadId,
            downloadIds: result.downloadIds || [],
            linkType: result.linkType
        };
    },
    async handleDeezerDownload(context) {
        const deezerMetadata = this.buildDeezerMetadata(context);
        const response = await this.postDeezerAddWithSettings({
            url: context.url,
            bitrate: context.bitrate,
            destinationId: context.destinationId,
            metadata: deezerMetadata
        });

        if (!response.ok) {
            return this.handleDeezerApiError(response, context);
        }

        const result = await response.json();
        const alreadyQueuedResult = this.handleAlreadyQueuedResult(result, {
            url: context.url,
            bitrate: context.bitrate,
            destinationFolderId: context.destinationId,
            options: context.options,
            linkType: result.linkType || ''
        });
        if (alreadyQueuedResult) return alreadyQueuedResult;

        const deferredResult = this.handleDeferredResult(result, {
            url: context.url,
            bitrate: context.bitrate,
            destinationFolderId: context.destinationId,
            options: context.options,
            linkType: result.linkType || '',
            logMessage: result.message || 'Queued items for background matching'
        });
        if (deferredResult) return deferredResult;

        const completedResult = this.handleDeezerCompletedResult(result, context);
        if (completedResult) return completedResult;

        throw this.buildResultError(result, 'Failed to add to queue');
    },
    async tryHandleSpotifyDownload(context) {
        if (!this.isSpotifyUrl(context.url)) {
            return null;
        }
        const metadata = context.options?.metadata && typeof context.options.metadata === 'object'
            ? context.options.metadata
            : null;
        const result = await this.postDownloadIntent({
            resolveImmediately: true,
            intents: [{
                sourceService: 'spotify',
                sourceUrl: context.url,
                spotifyId: this.extractSpotifyId(context.url),
                deezerId: metadata?.deezerId || undefined,
                preferredEngine: context.intentContext.preferredEngine || undefined,
                quality: context.intentContext.preferredQuality || undefined,
                title: metadata?.title || undefined,
                artist: metadata?.artist || undefined,
                album: metadata?.album || undefined,
                albumArtist: metadata?.albumArtist || undefined,
                isrc: metadata?.isrc || undefined,
                cover: metadata?.cover || undefined,
                durationMs: Number(metadata?.durationMs || 0) || undefined,
                position: Number(metadata?.position || 0) || undefined,
                allowQualityUpgrade: context.intentContext.allowQualityUpgrade
            }],
            destinationFolderId: context.destinationId
        });

        const queuedResult = this.handleQueuedResult(result, {
            url: context.url,
            bitrate: context.bitrate,
            destinationFolderId: context.destinationId,
            options: context.options,
            queueType: 'spotify',
            engine: result.engine || '',
            linkType: result.engine || 'spotify',
            logLabel: 'spotify intent'
        });
        if (queuedResult) return queuedResult;

        const deferredResult = this.handleDeferredResult(result, {
            url: context.url,
            bitrate: context.bitrate,
            destinationFolderId: context.destinationId,
            options: context.options,
            linkType: 'spotify'
        });
        if (deferredResult) return deferredResult;

        return this.handleIntentTerminalResult(
            result,
            context,
            result.engine || 'spotify',
            'Failed to add to queue');
    },
    async executeAddToQueueBySource(context) {
        const backgroundIntentResult = await this.tryHandleBackgroundIntent(context);
        if (backgroundIntentResult) {
            return backgroundIntentResult;
        }

        const handlers = [
            this.tryHandleQobuzIsrcDownload,
            this.tryHandleAmazonDownload,
            this.tryHandleQobuzDownload,
            this.tryHandleTidalDownload,
            this.tryHandleAppleDownload,
            this.tryHandleSpotifyDownload
        ];

        for (const handler of handlers) {
            const result = await handler.call(this, context);
            if (result) {
                return result;
            }
        }

        return this.handleDeezerDownload(context);
    },
    resolveIntentSourceService(url) {
        if (this.isQobuzUrl(url)) return 'qobuz';
        if (this.isAmazonUrl(url)) return 'amazon';
        if (this.isTidalUrl(url)) return 'tidal';
        if (this.isAppleUrl(url)) return 'apple';
        if (this.isSpotifyUrl(url)) return 'spotify';

        const parsed = this.tryParseAbsoluteUrl(url);
        if (!parsed) return null;
        if (this.hostMatches(parsed.hostname, ['youtube.com', 'youtu.be'])) return 'ytmusic';
        if (this.hostMatches(parsed.hostname, ['boomplay.com'])) return 'boomplay';
        if (this.hostMatches(parsed.hostname, ['deezer.com'])) return 'deezer';
        return null;
    },
    async tryHandleBackgroundIntent(context) {
        const isrcToken = this.extractIsrcToken(context.url);
        if (isrcToken) {
            return null;
        }

        const sourceService = this.resolveIntentSourceService(context.url);
        if (!sourceService) {
            return null;
        }

        return this.enqueueIntentWithPreference({
            sourceService,
            sourceUrl: context.url,
            isrc: '',
            url: context.url,
            bitrate: context.bitrate,
            destinationId: context.destinationId,
            options: context.options,
            intentContext: context.intentContext,
            notify: context.notify,
            notifyQueue: context.notifyQueue,
            resolveImmediately: sourceService === 'ytmusic'
        });
    },
    handleAddToQueueError(error, { url, bitrate, destinationId, options, notify }) {
        const errorMessage = error?.message || 'Unknown error';
        console.error('Error adding to download queue:', error);
        const isSkip = error?.skipLike === true;
        if (isSkip) {
            const skipDetail = this.resolveSkipToastMessage(error?.reasonCodes || [], errorMessage);
            notify(skipDetail, 'warning', {}, {
                skipped: 1,
                reasonCodes: error?.reasonCodes || [],
                skipDetail
            });
            this.logDownloadEvent('warning', `skipped: ${errorMessage}`);
        } else {
            const unresolvedRecording = (error?.reasonCodes || []).includes('unresolved_engine_identity');
            notify(unresolvedRecording ? errorMessage : `Failed to add to queue: ${errorMessage}`, 'error');
            this.logDownloadEvent('error', `failed to add: ${errorMessage}`);
        }
        const shouldKeepPending = error?.name === 'AbortError'
            || Number(error?.status || 0) >= 500
            || Number(error?.status || 0) === 408
            || Number(error?.status || 0) === 429
            || /network|failed to fetch|load failed|the network connection/i.test(String(errorMessage));
        if (!options.skipPending && !shouldKeepPending) {
            this.removePendingQueueItem({ url, bitrate, destinationFolderId: destinationId });
        }
        return {
            success: false,
            skipped: isSkip,
            skipCategory: isSkip ? this.classifySkipReason(error?.reasonCodes || [], errorMessage) : '',
            errorMessage,
            reasonCodes: Array.isArray(error?.reasonCodes) ? error.reasonCodes : []
        };
    },
    // Add URL to download queue
    async addToQueue(url, bitrate = 0, destinationFolderId = null, options = {}) {
        const normalizedUrl = String(url || '').trim();
        const { notify, notifyQueue } = this.createQueueNotifier(options, normalizedUrl);
        const destinationId = destinationFolderId ?? this.getDestinationFolderId(true);
        const validationError = this.validateQueueInput(url, normalizedUrl, destinationFolderId, destinationId);
        if (validationError) {
            return validationError;
        }

        this.addPendingQueueIfNeeded(url, bitrate, destinationId, options);
        const lockId = this.acquireInFlightLock(normalizedUrl, destinationId);

        try {
            await this.ensureSettingsLoaded();
            const intentContext = this.buildIntentContext(options);
            return await this.executeAddToQueueBySource({
                url,
                bitrate,
                destinationId,
                options,
                notify,
                notifyQueue,
                intentContext
            });
        } catch (error) {
            return this.handleAddToQueueError(error, {
                url,
                bitrate,
                destinationId,
                options,
                notify
            });
        } finally {
            this.releaseInFlightLock(normalizedUrl, lockId);
        }
    },

    // Add multiple URLs to download queue
    async addMultipleToQueue(urls, bitrate = 0) {
        if (!urls || urls.length === 0) {
            this.showNotification('No URLs provided', 'error');
            return;
        }

        const destinationId = this.getDestinationFolderId(true);
        if (destinationId === null && document.querySelector('.download-destination-select')) {
            return;
        }

        const dedupedUrls = [];
        const seenUrls = new Set();
        let inputDuplicates = 0;
        for (const rawUrl of urls) {
            const normalizedUrl = String(rawUrl || '').trim();
            if (!normalizedUrl) {
                continue;
            }
            if (seenUrls.has(normalizedUrl)) {
                inputDuplicates++;
                continue;
            }
            seenUrls.add(normalizedUrl);
            dedupedUrls.push(normalizedUrl);
        }

        if (dedupedUrls.length === 0) {
            const duplicateOnlyMessage = inputDuplicates > 0
                ? `No new URLs to add (${inputDuplicates} duplicate input(s) removed).`
                : 'No valid URLs to add.';
            this.showNotification(duplicateOnlyMessage, inputDuplicates > 0 ? 'warning' : 'error');
            return;
        }

        const results = { inputDuplicates };

        const appleBatch = dedupedUrls.length > 0 && dedupedUrls.every((entry) => this.isAppleUrl(entry));
        const appleMode = appleBatch ? this.getAppleNotificationMode() : 'detailed';

        // Persist the full bulk selection up front so queue submission survives page navigation.
        this.enqueuePendingQueueItems(dedupedUrls, bitrate, destinationId);

        const chunkSize = 20;
        const concurrency = 4;
        for (let index = 0; index < dedupedUrls.length; index += chunkSize) {
            const chunk = dedupedUrls.slice(index, index + chunkSize);
            await this.enqueueBatchChunk(chunk, bitrate, destinationId, results, concurrency);
        }

        if (appleMode !== 'off') {
            this.showBatchQueueSummary(results);
        }
    },
    async enqueueBatchChunk(urls, bitrate, destinationId, results, concurrency) {
        const queue = [...urls];
        const workers = Array.from({ length: Math.max(1, Math.min(concurrency, queue.length)) }, async () => {
            while (queue.length > 0) {
                const url = queue.shift();
                if (!url) {
                    continue;
                }

                try {
                    const outcome = await this.addToQueue(url, bitrate, destinationId, {
                        skipPending: false,
                        pendingPrequeued: true,
                        silent: true
                    });
                    this.recordBatchQueueOutcome(results, outcome);
                } catch (error) {
                    this.recordBatchQueueError(results, url, error);
                }
            }
        });

        await Promise.all(workers);
    },
    recordBatchQueueOutcome(results, outcome) {
        // Single and bulk submissions use the same classification and real queue identifiers.
        Object.assign(results, this.aggregateQueueOutcomes([
            results,
            this.normalizeQueueOutcome(outcome)
        ]));
    },
    recordBatchQueueError(results, url, error) {
        this.recordBatchQueueOutcome(results, {
            failed: 1,
            errorMessage: `${url}: ${error?.message || 'Unknown error'}`
        });
    },
    collectReasonCodes(result) {
        if (Array.isArray(result?.reasonCodes) && result.reasonCodes.length > 0) {
            return result.reasonCodes;
        }
        if (result?.reasonCode) {
            return [result.reasonCode];
        }
        if (result?.skippedReasons && typeof result.skippedReasons === 'object') {
            return Object.keys(result.skippedReasons);
        }
        return [];
    },
    showBatchQueueSummary(results) {
        // Aggregation preserves the same structured evidence used by individual confirmations.
        this.presentQueueResults([this.batchResultAsOutcome(results)], { bypassAppleGate: true });
    },
    batchResultAsOutcome(results) {
        // Older callers may supply these field names. They are never evidence of admission:
        // only the preserved queue IDs can establish that an item was queued.
        return {
            ...results,
            pending: results?.pending ?? results?.deferred,
            failures: results?.failures ?? results?.errors
        };
    },
    getBatchQueueToastType(results) {
        return this.composeQueueOutcome(this.normalizeQueueOutcome(this.batchResultAsOutcome(results)))?.type || 'error';
    },
    buildDeferredBatchQueueMessage(results) {
        return this.composeQueueOutcome(this.normalizeQueueOutcome({ deferredCount: Number(results?.deferred) || 0 }))?.message || '';
    },
    loadPendingQueue() {
        try {
            const raw = localStorage.getItem('download-pending-queue');
            const parsed = raw ? JSON.parse(raw) : [];
            return Array.isArray(parsed) ? parsed : [];
        } catch (error) {
            console.warn('Failed to load pending download queue', error);
            return [];
        }
    },
    savePendingQueue(items) {
        if (!items || items.length === 0) {
            localStorage.removeItem('download-pending-queue');
            return;
        }
        localStorage.setItem('download-pending-queue', JSON.stringify(items));
    },
    enqueuePendingQueueItems(urls, bitrate, destinationFolderId) {
        const pending = this.loadPendingQueue();
        urls.forEach((url) => {
            pending.push({
                url,
                bitrate,
                destinationFolderId: destinationFolderId || null
            });
        });
        this.savePendingQueue(pending);
    },
    addPendingQueueItem(item) {
        const pending = this.loadPendingQueue();
        const entry = {
            url: item.url,
            bitrate: item.bitrate,
            destinationFolderId: item.destinationFolderId ?? null
        };
        if (item?.metadata && typeof item.metadata === 'object') {
            entry.metadata = item.metadata;
        }
        pending.push(entry);
        this.savePendingQueue(pending);
    },
    removePendingQueueItem(item) {
        const pending = this.loadPendingQueue();
        const index = pending.findIndex((entry) => entry.url === item.url &&
            Number(entry.bitrate) === Number(item.bitrate) &&
            String(entry.destinationFolderId || '') === String(item.destinationFolderId || ''));
        if (index !== -1) {
            pending.splice(index, 1);
            this.savePendingQueue(pending);
        }
    },
    async processPendingQueue(options = {}) {
        if (this.queue.isProcessing) {
            return { resumed: 0 };
        }
        const notifyResumeStart = typeof options?.notifyResumeStart === 'function'
            ? options.notifyResumeStart
            : null;
        const pending = this.loadPendingQueue();
        if (!pending.length) {
            return { resumed: 0 };
        }
        this.queue.isProcessing = true;
        let resumed = 0;
        try {
            while (pending.length > 0) {
                const next = pending.shift();
                this.savePendingQueue(pending);
                if (!next?.url) {
                    continue;
                }
                const outcome = await this.addToQueue(next.url, next.bitrate || 0, next.destinationFolderId ?? null, {
                    skipPending: true,
                    silent: true,
                    metadata: next?.metadata && typeof next.metadata === 'object' ? next.metadata : undefined
                });
                if (outcome?.success || outcome?.deferred || outcome?.alreadyQueued) {
                    resumed++;
                    if (resumed === 1 && notifyResumeStart) {
                        notifyResumeStart();
                    }
                }
            }
            return { resumed };
        } finally {
            this.queue.isProcessing = false;
        }
    },
    resumePendingQueue() {
        if (document.visibilityState === 'hidden') {
            document.addEventListener('visibilitychange', () => {
                if (document.visibilityState === 'visible') {
                    this.resumePendingQueue();
                }
            }, { once: true });
            return;
        }
        this.processPendingQueue({
            notifyResumeStart: () => {
                if (!this.queue.resumeNotified) {
                    this.queue.resumeNotified = true;
                    this.showNotification('Retrying saved download requests.', 'warning');
                }
            }
        });
    },

    normalizeEngine(type) {
        if (!type) return 'deezer';
        const raw = String(type).toLowerCase();
        if (raw.includes('apple')) return 'apple';
        if (raw.includes('tidal')) return 'tidal';
        if (raw.includes('amazon')) return 'amazon';
        if (raw.includes('qobuz')) return 'qobuz';
        if (raw.includes('deezer')) return 'deezer';
        return raw;
    },
    resolveEngine(engine, sourceService) {
        if (sourceService) return sourceService;
        if (engine && String(engine).toLowerCase() === 'multisource') {
            return 'deezer';
        }
        return engine || '';
    },
    getPreferredEngineFromUi() {
        const source = document.getElementById('downloadSource');
        const value = source?.value || this.settings?.service || null;
        if (!value) {
            return null;
        }
        return String(value).toLowerCase();
    },
    getPreferredQualityForEngine(engine) {
        if (!engine) {
            return null;
        }
        const normalized = String(engine).toLowerCase();
        if (normalized === 'apple') {
            return document.getElementById('applePreferredAudioProfile')?.value
                || this.settings?.appleMusic?.preferredAudioProfile
                || null;
        }
        if (normalized === 'qobuz') {
            return document.getElementById('multisource-qobuzQuality')?.value
                || this.settings?.qobuzQuality
                || null;
        }
        if (normalized === 'tidal') {
            return document.getElementById('multisource-tidalQuality')?.value
                || this.settings?.tidalQuality
                || null;
        }
        if (normalized === 'deezer') {
            return document.getElementById('maxBitrate')?.value
                || this.settings?.maxBitrate
                || null;
        }
        return null;
    },
    tryParseAbsoluteUrl(url) {
        if (typeof url !== 'string') {
            return null;
        }

        const trimmed = url.trim();
        if (!trimmed) {
            return null;
        }

        try {
            const parsed = new URL(trimmed);
            const protocol = parsed.protocol.toLowerCase();
            if (protocol !== 'http:' && protocol !== 'https:') {
                return null;
            }
            return parsed;
        } catch {
            return null;
        }
    },
    hostMatches(host, allowedHosts) {
        const normalizedHost = String(host || '').toLowerCase();
        return allowedHosts.some((allowedHost) =>
            normalizedHost === allowedHost || normalizedHost.endsWith(`.${allowedHost}`));
    },
    isQobuzUrl(url) {
        const parsed = this.tryParseAbsoluteUrl(url);
        return !!parsed && this.hostMatches(parsed.hostname, ['qobuz.com']);
    },
    extractIsrcToken(url) {
        if (typeof url !== 'string') {
            return '';
        }
        const match = /^isrc:([A-Za-z0-9-]+)$/.exec(url.trim());
        return match ? match[1] : '';
    },
    isAmazonUrl(url) {
        const parsed = this.tryParseAbsoluteUrl(url);
        if (!parsed) {
            return false;
        }

        const host = parsed.hostname.toLowerCase();
        const path = parsed.pathname.toLowerCase();
        if (host === 'music.amazon.com' || host.endsWith('.music.amazon.com') || host.startsWith('music.amazon.')) {
            return true;
        }

        const isAmazonDomain = host === 'amazon.com' || host.endsWith('.amazon.com') || host.startsWith('amazon.');
        return isAmazonDomain && path.startsWith('/music');
    },
    isTidalUrl(url) {
        return !!this.extractInternalTidalTrackId(url);
    },
    extractInternalTidalTrackId(url) {
        if (typeof url !== 'string') {
            return '';
        }
        const trimmed = url.trim();
        if (!trimmed) {
            return '';
        }
        if (/^\d+$/.test(trimmed)) {
            return trimmed;
        }
        const internalMatch = /^tidal:track:(\d+)$/i.exec(trimmed);
        return internalMatch ? (internalMatch[1] || '') : '';
    },
    isAppleUrl(url) {
        const parsed = this.tryParseAbsoluteUrl(url);
        return !!parsed && this.hostMatches(parsed.hostname, ['music.apple.com', 'itunes.apple.com']);
    },
    isAppleVideoUrl(url) {
        const lower = typeof url === 'string' ? url.toLowerCase() : '';
        return lower.includes('/music-video/')
            || lower.includes('/music-videos/')
            || lower.includes('/video/');
    },
    isSpotifyUrl(url) {
        if (typeof url !== 'string') {
            return false;
        }

        const trimmed = url.trim();
        if (!trimmed) {
            return false;
        }

        if (trimmed.toLowerCase().startsWith('spotify:')) {
            return true;
        }

        const parsed = this.tryParseAbsoluteUrl(trimmed);
        return !!parsed && this.hostMatches(parsed.hostname, ['spotify.com']);
    },
    extractSpotifyId(url) {
        if (!url) return '';
        const match = /(?:spotify:track:|open\.spotify\.com\/track\/)([A-Za-z0-9]+)/.exec(String(url));
        return match ? match[1] : '';
    },
    async readApiBody(response) {
        const contentType = response?.headers?.get('content-type') || '';
        const text = await response.text();
        const trimmed = String(text || '').trim();
        if (!trimmed) {
            return { payload: null, rawText: '' };
        }

        if (contentType.includes('application/json')) {
            try {
                return { payload: JSON.parse(trimmed), rawText: trimmed };
            } catch {
                return { payload: null, rawText: trimmed };
            }
        }

        try {
            return { payload: JSON.parse(trimmed), rawText: trimmed };
        } catch {
            return { payload: null, rawText: trimmed };
        }
    },
    getReasonCodes(payload) {
        if (!payload || typeof payload !== 'object' || !Array.isArray(payload.reasonCodes)) {
            return [];
        }
        return payload.reasonCodes
            .map((value) => String(value || '').trim())
            .filter(Boolean);
    },
    reasonCodeToMessage(reasonCode) {
        const map = {
            library_duplicate: 'Matching file already exists in your library.',
            library_quality_not_higher: 'Requested quality is not higher than your local file.',
            queue_duplicate: 'Matching track is already in the download queue.',
            queue_insert_ignored: 'Track was skipped because a matching queued item already exists.',
            blocklist_match: 'Track is blocked by your Media Management blocklist.',
            destination_invalid: 'Destination folder is invalid.',
            invalid_payload: 'Download payload is invalid.'
        };
        return map[String(reasonCode || '').toLowerCase()] || '';
    },
    resolveStringPayloadMessage(payload) {
        if (typeof payload !== 'string') {
            return '';
        }
        return payload.trim();
    },
    resolveObjectPayloadMessage(payload) {
        if (!payload || typeof payload !== 'object') {
            return '';
        }
        const message = typeof payload.message === 'string' ? payload.message.trim() : '';
        if (message && !/^nothing queued\.?$/i.test(message)) {
            return message;
        }
        return typeof payload.error === 'string' ? payload.error.trim() : '';
    },
    resolveReasonCodeMessage(payload) {
        const reasonCodes = this.getReasonCodes(payload);
        if (reasonCodes.length === 0) {
            return '';
        }
        const mapped = this.reasonCodeToMessage(reasonCodes[0]);
        return mapped || reasonCodes[0].replaceAll('_', ' ');
    },
    resolveApiMessage(payload, fallbackMessage) {
        return this.resolveStringPayloadMessage(payload)
            || this.resolveObjectPayloadMessage(payload)
            || this.resolveReasonCodeMessage(payload)
            || fallbackMessage;
    },
    isAlreadyQueuedMessage(message) {
        return /already\s+queued|already\s+in\s+queue|matching\s+track\s+is\s+already\s+in\s+queue/i.test(String(message || ''));
    },
    isSkipReason(reasonCodes, message) {
        const skipCodes = new Set([
            'library_duplicate',
            'library_quality_not_higher',
            'queue_duplicate',
            'queue_insert_ignored',
            'blocklist_match'
        ]);
        return reasonCodes.some((code) => skipCodes.has(String(code || '').toLowerCase()))
            || /(^|\s)skipped:|not higher than|already exists in library|already in queue|currently downloading|blocklist/i.test(String(message || ''));
    },
    classifySkipReason(reasonCodes, message) {
        const normalizedCodes = Array.isArray(reasonCodes)
            ? reasonCodes.map((code) => String(code || '').trim().toLowerCase()).filter(Boolean)
            : [];
        if (normalizedCodes.includes('blocklist_match') || /blocklist/i.test(String(message || ''))) {
            return 'blocked';
        }
        if (normalizedCodes.includes('library_duplicate')
            || normalizedCodes.includes('library_quality_not_higher')
            || /already exists in (your )?library|local file/i.test(String(message || ''))) {
            return 'library';
        }
        if (normalizedCodes.includes('queue_duplicate')
            || normalizedCodes.includes('queue_insert_ignored')
            || /already (queued|in queue)|currently downloading/i.test(String(message || ''))) {
            return 'queue';
        }
        return 'skipped';
    },
    resolveSkipToastMessage(reasonCodes, message) {
        const category = this.classifySkipReason(reasonCodes, message);
        if (category === 'blocked') {
            return 'Not queued: this item is blocked by your Media Management blocklist.';
        }
        if (category === 'library') {
            return 'Not queued: this item is already in your library.';
        }
        if (category === 'queue') {
            return 'Not queued: this item is already in the download queue.';
        }
        return message || 'Not queued: this item was skipped.';
    },
    buildResultError(result, fallbackMessage) {
        const reasonCodes = this.getReasonCodes(result);
        const message = this.resolveApiMessage(result, fallbackMessage);
        const error = new Error(message);
        error.reasonCodes = reasonCodes;
        error.alreadyQueued = Boolean(result?.alreadyQueued) || this.isAlreadyQueuedMessage(message);
        error.skipLike = this.isSkipReason(reasonCodes, message);
        return error;
    },
    async buildApiError(response, fallbackMessage = '') {
        const status = Number(response?.status || 0);
        const { payload, rawText } = await this.readApiBody(response);
        const reasonCodes = this.getReasonCodes(payload);
        const htmlResponse = /^\s*</.test(String(rawText || ''));
        const defaultMessage = fallbackMessage
            || (htmlResponse ? `Download API returned an HTML error page (${status || 'unknown status'}).` : rawText)
            || `HTTP error! status: ${status}`;
        const messageSource = htmlResponse ? payload : (payload ?? rawText);
        const message = this.resolveApiMessage(messageSource, defaultMessage);
        const error = new Error(message);
        error.status = status;
        error.reasonCodes = reasonCodes;
        error.alreadyQueued = Boolean(payload?.alreadyQueued) || this.isAlreadyQueuedMessage(message);
        error.skipLike = this.isSkipReason(reasonCodes, message);
        return error;
    },
    logDownloadEvent(level, message, downloadId, engineOverride) {
        if (!this.logger) return;
        const engine = engineOverride || (downloadId ? this.engineById[downloadId] : '') || 'deezer';
        const prefix = engine ? `[${engine}] ` : '';
        this.logger[level]?.(`${prefix}${message}`, { engine });
    },

    // -----------------------------------------------------------------------------------------
    // Shared queue-outcome contract.
    //
    // A single response (or addToQueue outcome) is normalized into one shape; normalized outcomes
    // are aggregated; one message, severity and action are composed from the aggregate; and the
    // composed message is rendered through the global toast renderer. Queue admission, dedupe and
    // engine selection happen before this point and are deliberately untouched here.
    // -----------------------------------------------------------------------------------------
    normalizeQueueOutcome(raw) {
        const source = raw && typeof raw === 'object' ? raw : {};
        const ids = [];
        // Only real identifiers count as confirmed admission. Booleans, objects and flags must never
        // become a queue item, whatever field they arrive in.
        const isQueueId = (value) => {
            if (typeof value === 'string') return value.trim().length > 0;
            if (typeof value === 'number') return Number.isFinite(value);
            return false;
        };
        const addIds = (value) => {
            if (Array.isArray(value)) {
                value.forEach((entry) => { if (isQueueId(entry)) ids.push(String(entry).trim()); });
            } else if (isQueueId(value)) {
                ids.push(String(value).trim());
            }
        };
        addIds(source.queued);
        addIds(source.downloadIds);
        addIds(source.downloadId);
        addIds(source.queueIds);
        // Re-normalizing an already normalized outcome must be a no-op.
        addIds(source.queuedIds);
        const queuedIds = [...new Set(ids)];

        // Server messages are plain text, never HTML. Do not regex-strip tags here: crafted
        // input can reconstruct executable markup after a naive replace. The shared toast
        // renderer writes this text with textContent, so keep the value verbatim (trimmed).
        const cleanText = (value) => typeof value === 'string' ? value.trim() : '';
        const cleanDetails = (values) => [...new Set((Array.isArray(values) ? values : [])
            .map(cleanText).filter(Boolean))];
        const reasonCodes = this.collectReasonCodes(source);
        const skippedReasons = {};
        const skippedDetails = cleanDetails(source.skippedDetails);
        const addSkipReason = (code, count) => {
            const key = String(code || '').trim();
            if (!key) return;
            skippedReasons[key] = (skippedReasons[key] || 0) + count;
            const mapped = this.reasonCodeToMessage(key);
            if (mapped && !skippedDetails.includes(mapped)) skippedDetails.push(mapped);
        };

        let alreadyQueued = Math.max(0, Number(source.alreadyQueued) || 0);
        let skipped = Math.max(0, Number(source.skipped ?? source.skippedCount) || 0);
        let failed = Math.max(0, Number(source.failed ?? source.failedCount) || 0);

        const explicitPending = Number.isFinite(source.deferredCount) || Number.isFinite(source.pending);
        let pending = Number.isFinite(source.deferredCount)
            ? Math.max(0, Number(source.deferredCount))
            : (source.deferred ? 1 : 0);
        if (Number.isFinite(source.pending)) {
            pending = Math.max(0, Number(source.pending));
        }
        // Only a bare legacy deferred flag is superseded by persisted IDs. An explicit pending
        // count describes separate requests and survives alongside admitted queue entries.
        if (queuedIds.length > 0 && !explicitPending) {
            pending = 0;
        }

        const failures = cleanDetails(source.failures);
        const message = cleanText(String(source.message || source.errorMessage || source.error || ''));
        const isSkip = this.isSkipReason(reasonCodes, message)
            || source.skipped === true || source.skipLike === true;
        const isGenericMessage = /^(nothing queued|item was not queued|no tracks were queued)\.?$/i.test(message);

        if (skipped > 0) {
            Object.entries(source.skippedReasons || {}).forEach(([code, count]) => {
                if (Number.isFinite(count) && count > 0) addSkipReason(code, count);
            });
            reasonCodes.forEach((code) => {
                if (!Object.hasOwn(skippedReasons, code)) addSkipReason(code, 1);
            });
        } else if (isSkip && failed === 0 && queuedIds.length === 0
            && alreadyQueued === 0 && pending === 0) {
            skipped = 1;
            reasonCodes.forEach((code) => addSkipReason(code, 1));
        }
        if (skipped > 0 && message && !isGenericMessage && !skippedDetails.includes(message)) {
            skippedDetails.push(message);
        }
        const suppliedSkipDetail = cleanText(source.skipDetail || source.skippedDetail);
        if (skipped > 0 && suppliedSkipDetail && !skippedDetails.includes(suppliedSkipDetail)) {
            skippedDetails.unshift(suppliedSkipDetail);
        }

        // Computed after skip classification: a reason-only duplicate is a skip exactly once,
        // never a skip and a failure at the same time.
        const noPositiveSignal = queuedIds.length === 0 && alreadyQueued === 0
            && skipped === 0 && pending === 0 && failed === 0;
        if (message && (failed > 0 || noPositiveSignal)) {
            failed = Math.max(failed, 1);
            if (!failures.includes(message)) failures.push(message);
        } else if (noPositiveSignal) {
            failed = Math.max(failed, 1);
        }

        return {
            queuedIds,
            queuedCount: queuedIds.length,
            alreadyQueued,
            skipped,
            skippedReasons,
            skippedDetails,
            failed,
            failures,
            pending,
            requestCount: Number.isFinite(source.requestCount)
                ? Math.max(0, Number(source.requestCount))
                : (queuedIds.length || skipped || alreadyQueued || pending || failed || 1)
        };
    },
    aggregateQueueOutcomes(outcomes) {
        const queuedIds = [];
        const skippedReasons = {};
        const skippedDetails = [];
        const failures = [];
        const summary = {
            queuedCount: 0,
            alreadyQueued: 0,
            skipped: 0,
            skippedReasons,
            skippedDetails,
            failed: 0,
            failures,
            pending: 0,
            requestCount: 0
        };
        (Array.isArray(outcomes) ? outcomes : [outcomes]).forEach((outcome) => {
            if (!outcome) return;
            (outcome.queuedIds || []).forEach((id) => {
                if (!queuedIds.includes(id)) queuedIds.push(id);
            });
            summary.alreadyQueued += Number(outcome.alreadyQueued) || 0;
            summary.skipped += Number(outcome.skipped) || 0;
            summary.failed += Number(outcome.failed) || 0;
            summary.pending += Number(outcome.pending) || 0;
            summary.requestCount += Number(outcome.requestCount) || 0;
            Object.entries(outcome.skippedReasons || {}).forEach(([reason, count]) => {
                skippedReasons[reason] = (skippedReasons[reason] || 0) + (Number(count) || 0);
            });
            (outcome.skippedDetails || []).forEach((detail) => {
                if (detail && !skippedDetails.includes(detail)) skippedDetails.push(String(detail));
            });
            (outcome.failures || []).forEach((failure) => {
                if (failure && !failures.includes(failure)) failures.push(failure);
            });
        });
        summary.queuedIds = queuedIds;
        summary.queuedCount = queuedIds.length;
        return summary;
    },
    composeQueueOutcome(summary, options = {}) {
        const queued = Number(summary?.queuedCount) || 0;
        const already = Number(summary?.alreadyQueued) || 0;
        const skipped = Number(summary?.skipped) || 0;
        const failed = Number(summary?.failed) || 0;
        const pending = Number(summary?.pending) || 0;
        if (queued + already + skipped + failed + pending === 0) {
            return null;
        }

        const parts = [];
        if (queued > 0) {
            parts.push(`Added ${queued} item${queued === 1 ? '' : 's'} to the queue.`);
        }
        if (already > 0) {
            parts.push(already === 1 ? 'Item already queued.' : `${already} items already queued.`);
        }
        if (skipped > 0) {
            parts.push(`${skipped} skipped.`);
            const skipDetail = (summary?.skippedDetails || []).find((entry) => typeof entry === 'string' && entry.trim());
            if (skipDetail) {
                parts.push(`${String(skipDetail).replace(/\.+$/, '')}.`);
            }
        }
        if (pending > 0) {
            parts.push(`Status pending for ${pending} download request(s). Check Downloads for the current status.`);
        }
        if (failed > 0) {
            parts.push(`${failed} failed.`);
        }

        const hasDetail = (summary?.failures || []).length > 0;
        const firstFailure = hasDetail ? String(summary.failures[0]) : '';
        let type;
        if (failed > 0 && queued === 0 && pending === 0 && already === 0 && skipped === 0) {
            // A pure rejection keeps the server's own words.
            const detail = firstFailure || 'Failed to add to queue.';
            const message = /^(failed to|http\b|error\b|could not|unable to)/i.test(detail)
                ? detail
                : `Failed to add to queue: ${detail}`;
            return { message, type: 'error', action: false };
        }
        if (failed > 0 && pending === 0) {
            // A confirmed failure with nothing still pending is an error. When requests are also
            // pending, the aggregate stays a warning: the final outcome is not known yet.
            type = 'error';
        } else if (queued > 0 && skipped === 0 && failed === 0 && pending === 0 && already === 0) {
            type = 'success';
        } else {
            type = 'warning';
        }

        let message = parts.join(' ');
        if (hasDetail && failed > 0 && queued === 0) {
            message = `${message} ${firstFailure}`;
        }
        const withAction = queued > 0 || pending > 0 || already > 0;
        return {
            message,
            type,
            action: withAction
                ? (options.action || { label: 'View', href: '/Activities?tab=downloads-content' })
                : false
        };
    },
    presentQueueResults(results, options = {}) {
        const outcomes = (Array.isArray(results) ? results : [results]).map((entry) => this.normalizeQueueOutcome(entry));
        const summary = this.aggregateQueueOutcomes(outcomes);
        const presentation = this.composeQueueOutcome(summary, options);
        if (presentation && !options.silent) {
            if (options.bypassAppleGate) {
                this.showQueuePresentation(presentation);
            } else {
                this.notifyAppleAware(
                    presentation.type === 'success' ? 'started' : 'failed',
                    presentation.message,
                    presentation.type,
                    {
                        outcome: summary,
                        options: presentation.action ? { action: presentation.action } : {},
                        url: options.url,
                        engine: options.engine,
                        linkType: options.linkType,
                        sourceService: options.sourceService
                    });
            }
        }
        return summary;
    },
    // Presents a single normalized-able result. Used by the client's own handlers.
    presentSingleOutcome(raw, context = {}, options = {}) {
        return this.presentQueueResults([raw], {
            silent: options.silent,
            url: context.url,
            engine: context.engine,
            linkType: context.linkType,
            sourceService: context.sourceService
        });
    },
    // Adapter for the Login verification endpoint, which reports a confirmed recovery count
    // without returning queue IDs. The count is explicit and is treated as confirmed admission.
    presentRecoveryCount(count, options = {}) {
        const amount = Math.max(0, Number(count) || 0);
        if (amount === 0) return null;
        return this.presentQueueResults(
            [{ queued: Array.from({ length: amount }, (_, index) => `recovery-${index}`) }],
            options);
    },
    showQueuePresentation(presentation) {
        this.showQueueToast(
            presentation.message,
            presentation.type,
            presentation.action ? { action: presentation.action } : {});
    },

    // Utility functions
    getCurrentUserId() {
        // Get current user ID from session/auth
        return 'anonymous'; // Placeholder
    },

    showNotification(message, type = 'info', options = {}) {
        globalThis.DeezSpoTag.ui.showToast(message, { ...options, type });
    },

    showQueueToast(message, type = 'success', options = {}) {
        const action = Object.prototype.hasOwnProperty.call(options, 'action')
            ? options.action
            : { label: 'View', href: '/Activities?tab=downloads-content' };
        this.showNotification(message, type, { ...options, action });
    },

    downloadSelectedTracks(trackIds, bitrate = 0) {
        const urls = trackIds.map(id => `https://www.deezer.com/track/${id}`);
        return this.addMultipleToQueue(urls, bitrate);
    }
};

// Initialize when DOM is ready
document.addEventListener('DOMContentLoaded', () => {
    DeezSpoTag.DownloadClient.init();
});

// Export for global access
DeezSpoTag.Download = DeezSpoTag.DownloadClient;
globalThis.DeezSpoTagDownload = DeezSpoTag.DownloadClient;
