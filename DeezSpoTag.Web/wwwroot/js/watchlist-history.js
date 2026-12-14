(() => {
    const TABLE_BODY_ID = "watchlist-history-body";
    const RUNS_TABLE_BODY_ID = "watchlist-history-runs-body";
    const DOM_CONTENT_LOADED = "DOMContentLoaded";
    const WATCHLIST_HISTORY_URL = "/api/history/watchlist";
    const WATCHLIST_CHECK_RUNS_URL = "/api/history/watchlist/runs";
    const SIGNALR_HUB_URL = "/activitiesHub";
    const REFRESH_INTERVAL_MS = 10000;
    const EVENT_REFRESH_DELAY_MS = 300;
    const FILTER_DEBOUNCE_MS = 300;
    const DEFAULT_LIMIT = 50;
    const MAX_LIMIT = 200;
    const DETAIL_PAGE_SIZE = 200;
    const EMPTY_HISTORY_HTML = "<tr><td colspan=\"6\">No legacy watchlist events match these filters.</td></tr>";
    const EMPTY_RUNS_HTML = "<tr><td colspan=\"5\">No playlist checks match these filters.</td></tr>";
    const LOADING_HISTORY_HTML = "<tr><td colspan=\"6\">Loading watchlist history…</td></tr>";
    const ERROR_PREFIX = "Failed to load watchlist history: ";
    const tableBody = document.getElementById(TABLE_BODY_ID);
    const runsTableBody = document.getElementById(RUNS_TABLE_BODY_ID);
    if (!tableBody && !runsTableBody) {
        return;
    }
    let refreshTimerId = null;
    let requestId = 0;
    let activeRequestId = 0;
    let requestInFlight = false;
    let initialized = false;
    let eventRefreshTimerId = null;
    let filterTimerId = null;
    let signalRConnection = null;
    const state = {
        mode: "runs",
        limit: DEFAULT_LIMIT,
        offset: 0,
        total: 0,
        lastSeenId: 0,
        lastSeenRunId: 0,
        expandedRuns: new Set(),
        runDetails: new Map()
    };
    const controls = {
        container: null,
        status: document.getElementById("watchlist-history-status"),
        prev: document.getElementById("watchlist-history-prev"),
        next: document.getElementById("watchlist-history-next"),
        refresh: document.getElementById("watchlist-history-refresh"),
        runsMode: document.getElementById("watchlist-history-mode-runs"),
        legacyMode: document.getElementById("watchlist-history-mode-legacy"),
        clearFilters: document.getElementById("watchlist-history-clear-filters"),
        sourceFilter: document.getElementById("watchlist-history-source-filter"),
        playlistFilter: document.getElementById("watchlist-history-playlist-filter"),
        statusFilter: document.getElementById("watchlist-history-status-filter"),
        fromFilter: document.getElementById("watchlist-history-from-filter"),
        toFilter: document.getElementById("watchlist-history-to-filter"),
        modeNote: document.getElementById("watchlist-history-mode-note"),
        runsTable: document.getElementById("watchlist-history-runs-table"),
        legacyTable: document.getElementById("watchlist-history-legacy-table")
    };

    const sourceLabels = {
        spotify: "Spotify",
        deezer: "Deezer",
        apple: "Apple Music",
        boomplay: "Boomplay",
        ytmusic: "YouTube Music",
        youtube: "YouTube Music",
        qobuz: "Qobuz",
        tidal: "Tidal",
        plex: "Plex",
        jellyfin: "Jellyfin",
        navidrome: "Navidrome",
        recommendations: "Recommendations",
        smarttracklist: "Smart tracklist"
    };
    const runStatusLabels = {
        running: "Running",
        completed: "Completed check",
        incomplete: "Incomplete check",
        failed: "Check failed",
        deferred: "Deferred"
    };
    const legacyStatusLabels = {
        queued: "Queued for download",
        completed: "Completed",
        failed: "Failed",
        unavailable: "Unavailable",
        deferred: "Deferred",
        metadata_refreshed: "Playlist details refreshed",
        source_updated: "Source playlist changed",
        missing_tracks_queued: "Missing tracks queued",
        duplicate_shared_track_linked: "Linked to existing download",
        watchlist_disabled: "Watchlist disabled",
        queue_budget_reached: "Queue budget reached",
        track_queue_deferred: "Download deferred",
        source_failure: "Source failure",
        skipped_already_available: "Already in library",
        skipped_already_queued: "Already queued",
        stale_claim_recovered: "Stale queue claim recovered",
        skipped_blocked: "Blocked by rules",
        skipped_unavailable_recheck_window: "Unavailable — recheck pending"
    };
    const trackCategoryLabels = {
        queued: "Queued for download",
        shared_queue_linked: "Linked to existing download",
        already_local: "Already in library",
        selected_for_admission: "Selected for download admission",
        blocked: "Blocked",
        unavailable: "Unavailable",
        unmapped: "Unmapped",
        failed: "Failed",
        deferred: "Deferred"
    };

    const escapeHtml = (value) => {
        if (value === null || value === undefined) {
            return "";
        }
        return String(value)
            .replaceAll("&", "&amp;")
            .replaceAll("<", "&lt;")
            .replaceAll(">", "&gt;")
            .replaceAll('"', "&quot;")
            .replaceAll("'", "&#39;");
    };

    const toTitleCase = (value) => {
        if (!value) {
            return "--";
        }
        return String(value)
            .replaceAll(/[_-]+/g, " ")
            .replaceAll(/\b\w/g, (char) => char.toUpperCase());
    };

    const formatTime = (value) => {
        if (!value) {
            return "--";
        }
        const date = new Date(value);
        if (Number.isNaN(date.getTime())) {
            return "--";
        }
        return date.toLocaleString();
    };

    const sourceLabel = (value) => sourceLabels[String(value || "").trim().toLowerCase()] || toTitleCase(value);

    function isHistoryTabActive() {
        const historyPane = document.getElementById("history-content");
        return !!historyPane?.classList.contains("active");
    }

    function clampLimit(limit) {
        const numeric = Number(limit);
        if (!Number.isFinite(numeric)) {
            return DEFAULT_LIMIT;
        }
        return Math.min(MAX_LIMIT, Math.max(1, Math.floor(numeric)));
    }

    function localDayBoundaryIso(value, endOfDay) {
        // Date inputs are calendar days in the viewer's timezone; convert the local
        // boundary to UTC instead of treating the typed date as a UTC day.
        if (!value) {
            return "";
        }
        const parts = String(value).split("-").map(Number);
        if (parts.length !== 3 || parts.some((part) => !Number.isFinite(part))) {
            return "";
        }
        const boundary = endOfDay
            ? new Date(parts[0], parts[1] - 1, parts[2], 23, 59, 59, 999)
            : new Date(parts[0], parts[1] - 1, parts[2], 0, 0, 0, 0);
        return Number.isNaN(boundary.getTime()) ? "" : boundary.toISOString();
    }

    function getFilters() {
        return {
            source: controls.sourceFilter?.value?.trim() || "",
            playlist: controls.playlistFilter?.value?.trim() || "",
            status: controls.statusFilter?.value?.trim() || "",
            fromUtc: localDayBoundaryIso(controls.fromFilter?.value || "", false),
            toUtc: localDayBoundaryIso(controls.toFilter?.value || "", true)
        };
    }

    function appendFilterParams(params) {
        const filters = getFilters();
        if (filters.source) params.set("source", filters.source);
        if (filters.playlist) params.set("playlist", filters.playlist);
        if (filters.status) params.set("status", filters.status);
        if (filters.fromUtc) params.set("fromUtc", filters.fromUtc);
        if (filters.toUtc) params.set("toUtc", filters.toUtc);
        return params;
    }

    function buildHistoryUrl(limit, offset, sinceId = 0) {
        const params = appendFilterParams(new URLSearchParams({
            limit: String(clampLimit(limit)),
            offset: String(Math.max(0, Math.floor(Number(offset) || 0))),
            _: String(Date.now())
        }));
        const normalizedSinceId = Math.max(0, Math.floor(Number(sinceId) || 0));
        if (normalizedSinceId > 0) {
            params.set("sinceId", String(normalizedSinceId));
        }
        return `${WATCHLIST_HISTORY_URL}?${params.toString()}`;
    }

    function buildRunsUrl(limit, offset) {
        const params = appendFilterParams(new URLSearchParams({
            limit: String(clampLimit(limit)),
            offset: String(Math.max(0, Math.floor(Number(offset) || 0))),
            _: String(Date.now())
        }));
        return `${WATCHLIST_CHECK_RUNS_URL}?${params.toString()}`;
    }

    function buildRunDetailUrl(runId, limit, offset) {
        const params = new URLSearchParams({
            limit: String(Math.min(500, Math.max(1, Math.floor(Number(limit) || DETAIL_PAGE_SIZE)))),
            offset: String(Math.max(0, Math.floor(Number(offset) || 0))),
            _: String(Date.now())
        });
        return `${WATCHLIST_CHECK_RUNS_URL}/${encodeURIComponent(runId)}?${params.toString()}`;
    }

    function updateLastSeenId(entries) {
        if (!Array.isArray(entries)) {
            return;
        }
        if (state.mode === "runs") {
            const maxId = entries.reduce((current, entry) => Math.max(current, Number(entry?.id) || 0), state.lastSeenRunId);
            state.lastSeenRunId = Math.max(state.lastSeenRunId, maxId);
            return;
        }
        const maxId = entries.reduce((current, entry) => Math.max(current, Number(entry?.id) || 0), state.lastSeenId);
        state.lastSeenId = Math.max(state.lastSeenId, maxId);
    }

    function inAppPlaylistUrl(source, sourceId) {
        // Playlist names open the playlist in-app on the Tracklist page, mirroring the
        // routes the browse pages and watchlist pages already use.
        const normalizedSource = String(source || "").trim().toLowerCase();
        const id = String(sourceId || "").trim();
        if (!normalizedSource || !id) {
            return "";
        }
        const encodedId = encodeURIComponent(id);
        switch (normalizedSource) {
            case "spotify":
                return `/Tracklist?id=${encodedId}&type=playlist&source=spotify`;
            case "deezer":
                return `/Tracklist?id=${encodedId}&type=playlist&source=deezer`;
            case "boomplay":
                return `/Tracklist?id=${encodedId}&type=playlist&source=boomplay`;
            case "audiomack":
                return `/Tracklist?id=${encodedId}&type=playlist&source=audiomack`;
            case "tidal":
                return `/Tracklist?id=${encodedId}&type=playlist&source=tidal`;
            case "apple": {
                if (id.includes("/")) {
                    return "";
                }
                const appleUrl = encodeURIComponent(`https://music.apple.com/us/playlist/${id}`);
                return `/Tracklist?id=${encodedId}&type=playlist&source=apple&appleUrl=${appleUrl}`;
            }
            case "ytmusic":
            case "youtube":
                return id.startsWith("VL")
                    ? `/Tracklist?id=${encodedId}&type=playlist&source=ytmusic`
                    : `/Tracklist?id=${encodedId}&type=playlist&source=youtube`;
            case "qobuz": {
                let collectionId = id;
                let sourceUrl = `https://play.qobuz.com/playlist/${id}`;
                if (/^https:\/\//i.test(id)) {
                    try {
                        const parsed = new URL(id);
                        if (parsed.hostname !== "www.qobuz.com" && parsed.hostname !== "play.qobuz.com") {
                            return "";
                        }
                        sourceUrl = parsed.href;
                        collectionId = parsed.pathname.split("/").filter(Boolean).pop() || id;
                    } catch {
                        return "";
                    }
                }
                return `/Tracklist?id=${encodeURIComponent(collectionId)}&type=playlist&source=qobuz&externalUrl=${encodeURIComponent(sourceUrl)}`;
            }
            default:
                return "";
        }
    }

    function playlistNameHtml(source, sourceId, name) {
        const text = escapeHtml(name);
        const url = inAppPlaylistUrl(source, sourceId);
        if (!url) {
            return text;
        }
        return `<a href="${escapeHtml(url)}" title="${escapeHtml(sourceId)}">${text}</a>`;
    }

    function legacyDisplayName(entry) {
        const name = String(entry.displayName || entry.name || "").trim();
        if (name && name !== String(entry.sourceId || "")) {
            return name;
        }
        const isPlaylist = String(entry.watchType || entry.collectionType || "").toLowerCase() === "playlist";
        return isPlaylist ? "Unknown playlist" : (name || "--");
    }

    function buildEntryRow(entry) {
        const isPlaylist = String(entry.watchType || entry.collectionType || "").toLowerCase() === "playlist";
        const name = isPlaylist
            ? playlistNameHtml(entry.source, entry.sourceId, legacyDisplayName(entry))
            : escapeHtml(legacyDisplayName(entry));
        const artistName = entry.artistName ? ` • ${escapeHtml(entry.artistName)}` : "";
        let watchLabel = entry.watchType || entry.collectionType || "";
        if (entry.watchType && entry.collectionType && entry.watchType !== entry.collectionType) {
            watchLabel = `${entry.watchType} ${entry.collectionType}`;
        }
        const statusKey = String(entry.status || "").trim().toLowerCase();
        const statusLabel = legacyStatusLabels[statusKey] || toTitleCase(entry.status);
        return `
<tr data-history-id="${escapeHtml(entry.id || "")}">
    <td data-label="Date">${escapeHtml(formatTime(entry.createdAt))}</td>
    <td data-label="Source">${escapeHtml(sourceLabel(entry.source))}</td>
    <td data-label="Type">${escapeHtml(toTitleCase(watchLabel))}</td>
    <td data-label="Name">${name}${artistName}</td>
    <td data-label="Tracks affected">${escapeHtml(entry.trackCount ?? "--")}</td>
    <td data-label="Status">${escapeHtml(statusLabel)}</td>
</tr>`;
    }

    function runSummaryParts(run) {
        const parts = [];
        const observed = Number(run?.observedTrackCount) || 0;
        const sourceTracks = Number(run?.sourceTrackCount) || 0;
        parts.push(`${observed} examined`);
        if (sourceTracks && sourceTracks !== observed) {
            parts.push(`${sourceTracks} in source playlist`);
        }
        const add = (value, label) => {
            const count = Number(value) || 0;
            if (count > 0) parts.push(`${count} ${label}`);
        };
        add(run?.alreadyLocalCount, "already in library");
        add(run?.selectedForAdmissionCount, "selected for download admission");
        add(run?.queuedCount, "queued");
        add(run?.sharedQueueLinkedCount, "linked to existing download");
        add(run?.blockedCount, "blocked");
        add(run?.unavailableCount, "unavailable");
        add(run?.unmappedCount, "unmapped");
        add(run?.failedCount, "failed");
        add(run?.deferredCount, "deferred");
        const hasActionableOutcome = [run?.selectedForAdmissionCount, run?.queuedCount, run?.sharedQueueLinkedCount, run?.blockedCount, run?.unavailableCount, run?.unmappedCount, run?.failedCount, run?.deferredCount]
            .some((value) => (Number(value) || 0) > 0);
        if (!hasActionableOutcome && String(run?.status || "").trim().toLowerCase() === "completed") {
            parts.push("No changes recorded");
        }
        return parts;
    }

    function buildRunRow(run) {
        const runId = Number(run?.id) || 0;
        const statusKey = String(run?.status || "").trim().toLowerCase();
        const statusLabel = runStatusLabels[statusKey] || toTitleCase(run?.status);
        const expanded = state.expandedRuns.has(runId);
        const summary = runSummaryParts(run).map(escapeHtml).join(" · ");
        const message = run?.message
            ? `<div class="watchlist-history-secondary mt-1">${escapeHtml(run.message)}</div>`
            : "";
        return `
<tr data-run-id="${escapeHtml(runId)}">
    <td data-label="Playlist check">
        <div class="watchlist-history-playlist-name">${playlistNameHtml(run?.source, run?.sourceId, run?.playlistName || "Unknown playlist")}</div>
        <div class="watchlist-history-secondary">${escapeHtml(formatTime(run?.startedAtUtc))}</div>
    </td>
    <td data-label="Source">${escapeHtml(sourceLabel(run?.source))}</td>
    <td data-label="Outcome">${escapeHtml(statusLabel)}</td>
    <td data-label="Check summary"><div class="watchlist-history-summary"><span>${summary || "No tracks examined"}</span></div>${message}</td>
    <td data-label="Details">
        <button type="button" class="btn btn-outline-secondary btn-sm watchlist-history-details-button" data-run-details="${escapeHtml(runId)}" aria-expanded="${expanded ? "true" : "false"}">${expanded ? "Hide details" : "Details"}</button>
    </td>
</tr>`;
    }

    function deliveryText(delivery) {
        if (!delivery) {
            return "Current delivery unavailable.";
        }
        const parts = [
            `${Number(delivery.downloadedOrLocalCount) || 0} in library`,
            `${Number(delivery.queuedCount) || 0} download pending`,
            `${Number(delivery.missingCount) || 0} still missing`,
            `${Number(delivery.unmappedCount) || 0} unmapped`
        ];
        const targets = Array.isArray(delivery.targets) ? delivery.targets : [];
        const targetText = targets.length === 0
            ? "No target servers configured"
            : targets.map((target) => {
                const synced = Number(target.syncedCount) || 0;
                const pending = Number(target.pendingCount) || 0;
                return synced === 0 && pending === 0
                    ? `${sourceLabel(target.targetService)}: no verified membership recorded`
                    : `${sourceLabel(target.targetService)}: ${synced} synced${pending ? `, ${pending} pending` : ""}`;
            }).join(" · ");
        return `${parts.join(" · ")}<br><span class="watchlist-history-secondary">Targets — ${escapeHtml(targetText)}</span>`;
    }

    function trackEventRow(event) {
        const categoryKey = String(event?.category || "").trim().toLowerCase();
        const label = trackCategoryLabels[categoryKey] || toTitleCase(event?.category);
        const title = event?.title || event?.trackSourceId || "Unknown track";
        const artist = event?.artist ? ` — ${event.artist}` : "";
        const rawReason = String(event?.reason || "").trim();
        const reason = rawReason && rawReason.toLowerCase() !== categoryKey && rawReason.toLowerCase() !== label.toLowerCase() ? rawReason : "";
        return `<li>
            <span><strong>${escapeHtml(title)}${escapeHtml(artist)}</strong> <span class="watchlist-history-secondary">${escapeHtml(sourceLabel(event?.source))}</span></span>
            <span class="watchlist-history-track-reason">${escapeHtml(label)}${reason ? ` — ${escapeHtml(reason)}` : ""}</span>
        </li>`;
    }

    function buildRunDetailRow(run, detail) {
        const runId = Number(run?.id) || 0;
        const tracks = Array.isArray(detail?.tracks) ? detail.tracks : [];
        const totalTracks = Number(detail?.totalTracks) || tracks.length;
        const shown = tracks.length;
        const trackList = detail?.error
            ? `<div class="watchlist-history-detail-error" role="alert">Failed to load this check's details: ${escapeHtml(detail.error)} <button type="button" class="btn btn-outline-secondary btn-sm ms-2" data-run-retry="${escapeHtml(runId)}">Retry</button></div>`
            : totalTracks === 0
                ? "<div class=\"text-muted small\">No actionable track outcomes were recorded for this check.</div>"
                : `<ul class=\"watchlist-history-track-list\">${tracks.map(trackEventRow).join("")}</ul>`;
        const moreError = detail?.loadMoreError && !detail?.error
            ? `<div class="watchlist-history-detail-error mt-2" role="alert">Failed to load more recorded tracks: ${escapeHtml(detail.loadMoreError)}</div>`
            : "";
        const moreButton = !detail?.error && totalTracks > shown
            ? `<button type=\"button\" class=\"btn btn-outline-secondary btn-sm mt-2\" data-run-more=\"${escapeHtml(runId)}\">Show more recorded tracks (${escapeHtml(totalTracks - shown)} remaining)</button>`
            : "";
        return `
<tr data-run-detail-for="${escapeHtml(runId)}">
    <td colspan="5" class="watchlist-history-detail-cell">
        <div class="watchlist-history-detail">
            <section>
                <h6>Recorded track outcomes</h6>
                ${trackList}
                ${moreError}
                ${moreButton}
            </section>
            <section>
                <h6>Current delivery</h6>
                <div class="watchlist-history-delivery"><span>${detail?.error ? "Current delivery could not be loaded." : detail?.deliveryError ? `Current delivery could not be refreshed: ${escapeHtml(detail.deliveryError)}` : deliveryText(detail?.currentDelivery)}</span></div>
                <div class="watchlist-history-secondary mt-1">Current delivery is separate from this check and may have changed since it ran.</div>
            </section>
        </div>
    </td>
</tr>`;
    }

    function renderEntries(entries) {
        if (state.mode === "runs") {
            if (!runsTableBody) return;
            if (!entries.length) {
                runsTableBody.innerHTML = EMPTY_RUNS_HTML;
                return;
            }
            let html = "";
            entries.forEach((run) => {
                html += buildRunRow(run);
                const runId = Number(run?.id) || 0;
                if (state.expandedRuns.has(runId)) {
                    const detail = state.runDetails.get(runId);
                    html += detail ? buildRunDetailRow(run, detail) : `<tr data-run-detail-for="${escapeHtml(runId)}"><td colspan="5" class="watchlist-history-detail-cell">Loading details…</td></tr>`;
                }
            });
            runsTableBody.innerHTML = html;
            bindRunDetailButtons();
            return;
        }
        if (tableBody) {
            tableBody.innerHTML = entries.length ? entries.map(buildEntryRow).join("") : EMPTY_HISTORY_HTML;
        }
    }

    function bindRunDetailButtons() {
        runsTableBody?.querySelectorAll("[data-run-details]").forEach((button) => {
            button.addEventListener("click", () => {
                void toggleRunDetails(Number(button.dataset.runDetails) || 0);
            });
        });
        runsTableBody?.querySelectorAll("[data-run-more]").forEach((button) => {
            button.addEventListener("click", () => {
                void loadMoreRunTracks(Number(button.dataset.runMore) || 0, button);
            });
        });
        runsTableBody?.querySelectorAll("[data-run-retry]").forEach((button) => {
            button.addEventListener("click", () => {
                void loadRunDetails(Number(button.dataset.runRetry) || 0);
            });
        });
    }

    async function toggleRunDetails(runId) {
        if (!runId) return;
        if (state.expandedRuns.has(runId)) {
            state.expandedRuns.delete(runId);
            renderEntries(currentEntries);
            return;
        }
        state.expandedRuns.add(runId);
        renderEntries(currentEntries);
        // Always refetch on expansion: a cached detail would serve stale track
        // outcomes and stale current delivery from an earlier visit to this row.
        await loadRunDetails(runId);
    }

    async function loadRunDetails(runId) {
        try {
            const response = await fetch(buildRunDetailUrl(runId, DETAIL_PAGE_SIZE, 0), { cache: "no-store" });
            if (!response.ok) throw new Error(await response.text());
            const payload = await response.json();
            state.runDetails.set(runId, {
                tracks: Array.isArray(payload?.tracks) ? payload.tracks : [],
                totalTracks: Number(payload?.totalTracks) || 0,
                currentDelivery: payload?.currentDelivery || null
            });
        } catch (error) {
            console.warn("Failed to load watchlist check details", error);
            state.runDetails.set(runId, { tracks: [], totalTracks: 0, currentDelivery: null, error: error.message || String(error) });
        }
        renderEntries(currentEntries);
    }

    async function loadMoreRunTracks(runId, button) {
        const detail = state.runDetails.get(runId);
        if (!detail || !runId) return;
        const offset = detail.tracks.length;
        if (button) button.disabled = true;
        try {
            const params = new URLSearchParams({ limit: String(DETAIL_PAGE_SIZE), offset: String(offset), _: String(Date.now()) });
            const response = await fetch(`${WATCHLIST_CHECK_RUNS_URL}/${encodeURIComponent(runId)}/tracks?${params.toString()}`, { cache: "no-store" });
            if (!response.ok) throw new Error(await response.text());
            const payload = await response.json();
            const entries = Array.isArray(payload?.entries) ? payload.entries : [];
            detail.tracks = detail.tracks.concat(entries);
            detail.totalTracks = Number(payload?.total) || detail.totalTracks;
            detail.loadMoreError = null;
            state.runDetails.set(runId, detail);
        } catch (error) {
            console.warn("Failed to load more watchlist check tracks", error);
            detail.loadMoreError = error.message || String(error);
            state.runDetails.set(runId, detail);
        }
        renderEntries(currentEntries);
    }

    async function refreshExpandedRunDeliveries() {
        // Current delivery is live state, not part of the recorded check: refresh it
        // for expanded rows on every list reload without discarding loaded track pages.
        if (!state.expandedRuns.size) {
            return;
        }
        const pending = [...state.expandedRuns].filter((runId) => state.runDetails.has(runId));
        await Promise.allSettled(pending.map(async (runId) => {
            const run = currentEntries.find((entry) => Number(entry?.id) === runId);
            const detail = state.runDetails.get(runId);
            if (!run || !detail) {
                return;
            }
            try {
                const params = new URLSearchParams({
                    source: String(run.source || ""),
                    sourceId: String(run.sourceId || ""),
                    _: String(Date.now())
                });
                const response = await fetch(`${WATCHLIST_HISTORY_URL}/current-delivery?${params.toString()}`, { cache: "no-store" });
                if (!response.ok) throw new Error(await response.text());
                detail.currentDelivery = await response.json();
                detail.deliveryError = null;
            } catch (error) {
                detail.deliveryError = error.message || String(error);
            }
            state.runDetails.set(runId, detail);
        }));
        renderEntries(currentEntries);
    }

    function populateStatusOptions() {
        if (!controls.statusFilter) return;
        const current = controls.statusFilter.value || "";
        const options = state.mode === "runs"
            ? [["", "All outcomes"], ["completed", "Completed check"], ["incomplete", "Incomplete check"], ["failed", "Check failed"], ["deferred", "Deferred"], ["running", "Running"]]
            : [["", "All outcomes"], ...Object.entries(legacyStatusLabels).map(([value, label]) => [value, label])];
        controls.statusFilter.innerHTML = options.map(([value, label]) => `<option value="${escapeHtml(value)}">${escapeHtml(label)}</option>`).join("");
        controls.statusFilter.value = options.some(([value]) => value === current) ? current : "";
    }

    function setMode(mode) {
        state.mode = mode === "legacy" ? "legacy" : "runs";
        state.offset = 0;
        state.total = 0;
        controls.runsMode?.classList.toggle("active", state.mode === "runs");
        controls.runsMode?.setAttribute("aria-pressed", state.mode === "runs" ? "true" : "false");
        controls.legacyMode?.classList.toggle("active", state.mode === "legacy");
        controls.legacyMode?.setAttribute("aria-pressed", state.mode === "legacy" ? "true" : "false");
        controls.runsMode?.classList.toggle("btn-secondary", state.mode === "runs");
        controls.runsMode?.classList.toggle("btn-outline-secondary", state.mode !== "runs");
        controls.legacyMode?.classList.toggle("btn-secondary", state.mode === "legacy");
        controls.legacyMode?.classList.toggle("btn-outline-secondary", state.mode !== "legacy");
        controls.runsTable?.classList.toggle("d-none", state.mode !== "runs");
        controls.legacyTable?.classList.toggle("d-none", state.mode !== "legacy");
        if (controls.modeNote) {
            controls.modeNote.textContent = state.mode === "runs"
                ? "Each row summarizes one playlist check. Expand a row for recorded track outcomes and current delivery; a check alone does not prove a server sync completed."
                : "Older aggregate events. Playlist names are resolved from saved playlist metadata where available; individual tracks were not recorded for older rows.";
        }
        populateStatusOptions();
    }

    function ensureControls() {
        if (controls.status && controls.prev && controls.next && controls.refresh) {
            return;
        }
        const controlsHost = (state.mode === "runs" ? runsTableBody : tableBody)?.closest("table")?.parentElement ?? null;
        if (!controlsHost || controls.container) return;
        const container = document.createElement("div");
        container.className = "d-flex flex-wrap justify-content-between align-items-center gap-2 mt-3";
        container.innerHTML = `
            <div id="watchlist-history-status" class="text-muted small">--</div>
            <div class="btn-group btn-group-sm" role="group" aria-label="Watchlist history pagination">
                <button type="button" class="btn btn-outline-secondary" id="watchlist-history-refresh">Refresh</button>
                <button type="button" class="btn btn-outline-secondary" id="watchlist-history-prev">Previous</button>
                <button type="button" class="btn btn-outline-secondary" id="watchlist-history-next">Next</button>
            </div>`;
        controlsHost.appendChild(container);
        controls.container = container;
        controls.status = container.querySelector("#watchlist-history-status");
        controls.refresh = container.querySelector("#watchlist-history-refresh");
        controls.prev = container.querySelector("#watchlist-history-prev");
        controls.next = container.querySelector("#watchlist-history-next");
        bindPaginationControls();
    }

    function bindPaginationControls() {
        if (controls.refresh?.dataset?.historyBound === "true") return;
        if (controls.refresh) controls.refresh.dataset.historyBound = "true";
        controls.refresh?.addEventListener("click", () => {
            void loadHistory({ force: true, showLoading: true });
        });
        controls.prev?.addEventListener("click", () => {
            const nextOffset = Math.max(0, state.offset - state.limit);
            if (nextOffset === state.offset) return;
            state.offset = nextOffset;
            void loadHistory({ force: true, showLoading: true });
        });
        controls.next?.addEventListener("click", () => {
            const nextOffset = state.offset + state.limit;
            if (nextOffset >= state.total) return;
            state.offset = nextOffset;
            void loadHistory({ force: true, showLoading: true });
        });
    }

    function bindFilterControls() {
        controls.runsMode?.addEventListener("click", () => {
            if (state.mode !== "runs") { setMode("runs"); void loadHistory({ force: true, showLoading: true }); }
        });
        controls.legacyMode?.addEventListener("click", () => {
            if (state.mode !== "legacy") { setMode("legacy"); void loadHistory({ force: true, showLoading: true }); }
        });
        const queueFilterLoad = () => {
            if (filterTimerId !== null) clearTimeout(filterTimerId);
            filterTimerId = setTimeout(() => {
                state.offset = 0;
                state.total = 0;
                state.lastSeenId = 0;
                state.lastSeenRunId = 0;
                void loadHistory({ force: true, showLoading: true });
            }, FILTER_DEBOUNCE_MS);
        };
        [controls.sourceFilter, controls.statusFilter, controls.fromFilter, controls.toFilter].forEach((element) => {
            element?.addEventListener("change", queueFilterLoad);
        });
        controls.playlistFilter?.addEventListener("input", queueFilterLoad);
        controls.clearFilters?.addEventListener("click", () => {
            if (controls.sourceFilter) controls.sourceFilter.value = "";
            if (controls.playlistFilter) controls.playlistFilter.value = "";
            if (controls.statusFilter) controls.statusFilter.value = "";
            if (controls.fromFilter) controls.fromFilter.value = "";
            if (controls.toFilter) controls.toFilter.value = "";
            queueFilterLoad();
        });
    }

    function updateControls() {
        if (!controls.status || !controls.prev || !controls.next) {
            return;
        }
        const total = Math.max(0, Number(state.total) || 0);
        const offset = Math.max(0, Number(state.offset) || 0);
        const limit = clampLimit(state.limit);
        if (total === 0) {
            controls.status.textContent = "No entries";
            controls.prev.disabled = true;
            controls.next.disabled = true;
            return;
        }
        const start = Math.min(total, offset + 1);
        const end = Math.min(total, offset + limit);
        controls.status.textContent = `Showing ${start}-${end} of ${total}`;
        controls.prev.disabled = requestInFlight || offset <= 0;
        controls.next.disabled = requestInFlight || end >= total;
    }

    function stopAutoRefresh() {
        if (refreshTimerId !== null) {
            clearInterval(refreshTimerId);
            refreshTimerId = null;
        }
        if (eventRefreshTimerId !== null) {
            clearTimeout(eventRefreshTimerId);
            eventRefreshTimerId = null;
        }
    }

    function startAutoRefresh() {
        if (refreshTimerId !== null) {
            return;
        }
        refreshTimerId = setInterval(() => {
            if (document.hidden || !isHistoryTabActive()) {
                return;
            }
            void loadHistory();
        }, REFRESH_INTERVAL_MS);
    }

    function syncAutoRefreshState() {
        if (!document.hidden && isHistoryTabActive()) {
            startAutoRefresh();
            return;
        }
        stopAutoRefresh();
    }

    let currentEntries = [];
    async function loadHistory(options = {}) {
        const force = options.force === true;
        const showLoading = options.showLoading === true;
        if (requestInFlight && !force) {
            return;
        }
        requestInFlight = true;
        ensureControls();
        updateControls();
        const activeBody = state.mode === "runs" ? runsTableBody : tableBody;
        if (showLoading && activeBody) {
            activeBody.innerHTML = state.mode === "runs"
                ? "<tr><td colspan=\"5\">Loading playlist checks…</td></tr>"
                : LOADING_HISTORY_HTML;
        }
        const currentRequestId = ++requestId;
        activeRequestId = currentRequestId;
        try {
            const url = state.mode === "runs"
                ? buildRunsUrl(state.limit, state.offset)
                : buildHistoryUrl(state.limit, state.offset);
            const response = await fetch(url, { cache: "no-store" });
            if (!response.ok) {
                throw new Error(await response.text());
            }
            const payload = await response.json();
            if (currentRequestId !== activeRequestId) {
                return;
            }
            const entries = Array.isArray(payload?.entries) ? payload.entries : [];
            state.total = Math.max(0, Number(payload?.total) || 0);
            state.limit = clampLimit(payload?.limit ?? state.limit);
            state.offset = Math.max(0, Number(payload?.offset) || state.offset);
            if (entries.length === 0) {
                if (state.offset > 0 && state.total > 0) {
                    state.offset = Math.max(0, state.offset - state.limit);
                    void loadHistory({ force: true, showLoading: true });
                    return;
                }
                currentEntries = [];
                renderEntries(entries);
                updateControls();
                return;
            }
            currentEntries = entries;
            updateLastSeenId(entries);
            renderEntries(entries);
            updateControls();
            if (state.mode === "runs") {
                await refreshExpandedRunDeliveries();
            }
        } catch (error) {
            if (currentRequestId !== activeRequestId) {
                return;
            }
            if (activeBody) {
                activeBody.innerHTML = `<tr><td colspan="${state.mode === "runs" ? "5" : "6"}">${ERROR_PREFIX}${escapeHtml(error.message || error)}</td></tr>`;
            }
            updateControls();
        } finally {
            if (currentRequestId === activeRequestId) {
                requestInFlight = false;
                updateControls();
            }
        }
    }

    async function loadChangedHistory() {
        if (requestInFlight) {
            return;
        }
        if (state.mode === "runs") {
            state.offset = 0;
            await loadHistory({ force: true, showLoading: false });
            return;
        }
        if (state.offset > 0 || state.lastSeenId <= 0) {
            state.offset = 0;
            await loadHistory({ force: true, showLoading: false });
            return;
        }
        try {
            // The sinceId query is filtered like the paged query and returns oldest
            // first, so paging forward from lastSeenId can neither skip rows (more
            // events than one limit) nor leak nonmatching rows into a filtered view.
            const collected = [];
            let total = state.total;
            for (let guard = 0; guard < 100; guard++) {
                const response = await fetch(buildHistoryUrl(state.limit, 0, state.lastSeenId), { cache: "no-store" });
                if (!response.ok) {
                    throw new Error(await response.text());
                }
                const payload = await response.json();
                const entries = Array.isArray(payload?.entries) ? payload.entries : [];
                if (Number.isFinite(Number(payload?.total))) {
                    total = Math.max(0, Number(payload.total));
                }
                if (!entries.length) {
                    break;
                }
                collected.push(...entries);
                updateLastSeenId(entries);
                if (entries.length < state.limit) {
                    break;
                }
            }
            state.total = total;
            if (!collected.length) {
                updateControls();
                return;
            }
            const seenIds = new Set();
            const merged = [];
            for (const entry of [...collected].reverse().concat(currentEntries)) {
                const id = String(entry?.id || "");
                if (id && seenIds.has(id)) {
                    continue;
                }
                if (id) {
                    seenIds.add(id);
                }
                merged.push(entry);
            }
            currentEntries = merged.slice(0, state.limit);
            renderEntries(currentEntries);
            updateControls();
        } catch (error) {
            console.warn("Failed to load changed watchlist history", error);
            await loadHistory({ force: true, showLoading: false });
        }
    }

    function queueEventRefresh() {
        if (document.hidden || !isHistoryTabActive()) {
            return;
        }
        if (eventRefreshTimerId !== null) {
            clearTimeout(eventRefreshTimerId);
        }
        eventRefreshTimerId = setTimeout(() => {
            void loadChangedHistory();
        }, EVENT_REFRESH_DELAY_MS);
    }

    function connectRealtime() {
        if (signalRConnection || !globalThis.signalR) {
            return;
        }
        signalRConnection = new globalThis.signalR.HubConnectionBuilder()
            .withUrl(SIGNALR_HUB_URL)
            .withAutomaticReconnect()
            .build();
        signalRConnection.on("watchlistHistoryChanged", queueEventRefresh);
        signalRConnection.start().catch((error) => {
            console.warn("Watchlist history realtime connection failed", error);
            signalRConnection = null;
        });
    }

    globalThis.DeezSpoTagWatchlistHistory = {
        refresh: (options) => loadHistory(options),
        syncAutoRefresh: () => syncAutoRefreshState()
    };

    function initializeWatchlistHistory() {
        if (initialized) {
            return;
        }
        initialized = true;
        setMode("runs");
        ensureControls();
        bindPaginationControls();
        bindFilterControls();
        connectRealtime();
        void loadHistory({ showLoading: true });
        syncAutoRefreshState();
    }

    if (document.readyState === "loading") {
        document.addEventListener(DOM_CONTENT_LOADED, initializeWatchlistHistory);
    } else {
        initializeWatchlistHistory();
    }
    document.addEventListener("visibilitychange", () => {
        syncAutoRefreshState();
        if (!document.hidden && isHistoryTabActive()) {
            void loadHistory({ showLoading: false });
        }
    });
    document.addEventListener("shown.bs.tab", (event) => {
        syncAutoRefreshState();
        const trigger = event?.target?.closest?.("[data-bs-toggle='tab']");
        const targetSelector = trigger?.dataset?.bsTarget;
        if (targetSelector === "#history-content") {
            void loadHistory({ force: true, showLoading: true });
        }
    });
    globalThis.addEventListener("focus", () => {
        if (!document.hidden && isHistoryTabActive()) {
            void loadHistory();
        }
    });
    globalThis.addEventListener("deezspotag:activities-live-update", () => {
        queueEventRefresh();
    });
    globalThis.addEventListener("beforeunload", stopAutoRefresh);
})();
