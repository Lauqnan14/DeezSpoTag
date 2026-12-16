(() => {
    const JOB_KEY = "autotagJobId";
    const STATUS_OK = "ok";
    const STATUS_TAGGED = "tagged";
    const STATUS_TAGGING = "tagging";
    const STATUS_ERROR = "error";
    const STATUS_REVIEW = "review";
    const STATUS_SKIPPED = "skipped";
    const STATUS_RUNNING = "running";
    const STATUS_COMPLETED = "completed";
    const STATUS_FAILED = "failed";
    const STATUS_PAUSED = "paused";
    const pollIntervalMs = 3000;
    const runningDetailRefreshMs = 6000;
    const idleDetailRefreshMs = 20000;
    const realtimeRefreshDelayMs = 300;
    const signalRHubUrl = "/activitiesHub";
    const weekDays = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];
    let pollTimer = null;
    let realtimeRefreshTimer = null;
    let dateRolloverTimer = null;
    let signalRConnection = null;

    const state = {
        currentFilter: "all",
        historyStatus: [],
        historyView: "tags",
        autoSwitchedHistoryView: null,
        manualHistoryViewSelection: false,
        liveJobId: null,
        liveJobPath: null,
        liveJobSummary: null,
        selectedRunSummary: null,
        archivedRuns: [],
        manualHistorySelection: false,
        selectedRunId: null,
        runSelectionMessage: null,
        selectedDate: null,
        calendarMonth: new Date(new Date().getFullYear(), new Date().getMonth(), 1),
        calendarRequestId: 0,
        calendarLoadKey: "",
        calendarLoadPromise: null,
        runsRequestId: 0,
        runDetailsRequestId: 0,
        lastLiveDetailsFetchedAt: 0,
        lastHistoryDetailsFetchedAt: 0,
        terminalHistorySyncedRunId: null,
        currentTodayToken: toDateToken(new Date())
    };

    const el = (id) => document.getElementById(id);

    function showToast(message, type = "info") {
        if (globalThis.DeezSpoTag?.showNotification) {
            globalThis.DeezSpoTag.showNotification(String(message || ""), type);
            return;
        }

        const safeType = ["success", "error", "warning", "info"].includes(type) ? type : "info";
        const toast = document.createElement("div");
        toast.className = `toast toast-${safeType}`;
        toast.textContent = String(message || "");
        document.body.appendChild(toast);
        setTimeout(() => toast.remove(), 3000);
    }

    function hasStatusUI() {
        return el("autotag-job") && el("autotag-state") && el("autotag-updated") && el("autotag-log");
    }

    function formatDuration(start, end) {
        if (!start) {
            return "00:00";
        }
        const startMs = new Date(start).getTime();
        const endMs = end ? new Date(end).getTime() : Date.now();
        const totalSeconds = Math.max(0, Math.floor((endMs - startMs) / 1000));
        const minutes = Math.floor(totalSeconds / 60);
        const seconds = totalSeconds % 60;
        return `${String(minutes).padStart(2, "0")}:${String(seconds).padStart(2, "0")}`;
    }

    function stripAnsi(value) {
        if (!value) {
            return value;
        }
        const esc = String.fromCodePoint(27);
        let output = String(value);
        while (true) {
            const start = output.indexOf(`${esc}[`);
            if (start === -1) {
                break;
            }

            const end = output.indexOf("m", start + 2);
            if (end === -1) {
                break;
            }

            output = `${output.slice(0, start)}${output.slice(end + 1)}`;
        }

        return output;
    }

    function escapeHtml(value) {
        if (value === null || value === undefined) {
            return "";
        }
        return String(value)
            .replaceAll("&", "&amp;")
            .replaceAll("<", "&lt;")
            .replaceAll(">", "&gt;")
            .replaceAll('"', "&quot;")
            .replaceAll("'", "&#39;");
    }

    function normalizeLogLines(logs) {
        if (Array.isArray(logs)) {
            return logs.map((line) => {
                if (line === null || line === undefined) {
                    return "";
                }
                return String(line);
            });
        }

        if (typeof logs === "string") {
            return [logs];
        }

        return [];
    }

    function toFileName(value) {
        if (!value) {
            return "--";
        }
        const normalized = value.replaceAll("\\", "/");
        const parts = normalized.split("/");
        return parts[parts.length - 1] || value;
    }

    function formatEnhancementFeature(value) {
        const normalized = String(value || "").trim().toLowerCase();
        switch (normalized) {
            case "tag-gap-fill":
                return "Gap Filling";
            case "folder-uniformity":
                return "Folder Uniformity";
            case "quality-checks":
                return "Quality Checks";
            case "sidecars":
                return "Sidecars";
            case "sidecars-lyrics":
                return "Sidecars · Lyrics";
            case "sidecars-covers":
                return "Sidecars · Covers";
            case "cover-maintenance":
                return "Sidecars · Covers";
            case "missing-core-metadata-discovery":
                return "Missing Core Metadata Discovery";
            case "missing-core-metadata-db-audit":
                return "Missing Core Metadata DB Audit";
            case "lyrics-refresh":
                return "Sidecars · Lyrics";
            case "folder-tag-alignment":
                return "Folder and File Template Alignment";
            case "technical-quality-upgrade":
                return "Technical Quality Upgrade";
            case "atmos-alternatives":
                return "Atmos Alternatives";
            default:
                return value || "--";
        }
    }

    function isSidecarPlatform(value) {
        const platform = String(value || "").toLowerCase();
        return platform === "sidecars"
            || platform === "sidecars-lyrics"
            || platform === "sidecars-covers"
            || platform === "lyrics-refresh"
            || platform === "cover-maintenance";
    }

    function isSidecarPhase(job) {
        return isSidecarPlatform(job?.lastStatus?.platform || job?.currentPhase);
    }

    function isFolderUniformityPhase(job) {
        return [job?.lastStatus?.platform, job?.currentPhase]
            .some((value) => String(value || "").trim().toLowerCase() === "folder-uniformity");
    }

    function autoSwitchHistoryView(job) {
        if (state.manualHistorySelection || state.manualHistoryViewSelection) {
            state.autoSwitchedHistoryView = null;
            return;
        }

        if (isFolderUniformityPhase(job)) {
            state.autoSwitchedHistoryView = "folder-uniformity";
            setHistoryView("folder-uniformity");
            return;
        }

        if (isSidecarPhase(job)) {
            state.autoSwitchedHistoryView = "sidecar";
            setHistoryView("sidecar");
            return;
        }

        if (state.autoSwitchedHistoryView) {
            state.autoSwitchedHistoryView = null;
            setHistoryView("tags");
        }
    }

    function updateEnhancementMetadata(job) {
        autoSwitchHistoryView(job);
        setText("autotag-enhancement-feature", formatEnhancementFeature(job?.enhancementFeature || job?.runIntent));
        setText("autotag-current-phase", formatEnhancementFeature(job?.currentPhase));
        const batchCount = Number(job?.batchCount || 0);
        const currentBatch = Number(job?.currentBatch || 0);
        setText("autotag-current-batch", batchCount > 0 ? `${currentBatch || 1} / ${batchCount}` : "--");
        const totalItems = Number(job?.totalItems || 0);
        const processedItems = Number(job?.processedItems || 0);
        setText("autotag-current-items", totalItems > 0 ? `${processedItems} / ${totalItems}` : "--");
    }

    function getStatusClass(status) {
        switch (status?.toLowerCase()) {
            case STATUS_OK:
            case STATUS_TAGGED:
                return "text-success";
            case STATUS_TAGGING:
                return "text-info";
            case STATUS_ERROR:
                return "text-danger";
            case STATUS_REVIEW:
                return "text-warning";
            case STATUS_SKIPPED:
            case STATUS_PAUSED:
                return "text-warning";
            default:
                return "";
        }
    }

    function setText(id, value) {
        const node = el(id);
        if (node) {
            node.textContent = value;
        }
    }

    function formatDate(value) {
        if (!value) {
            return "--";
        }
        const parsedDateToken = parseDateToken(value);
        const parsed = parsedDateToken ?? new Date(value);
        if (Number.isNaN(parsed.getTime())) {
            return "--";
        }
        return parsed.toLocaleDateString(undefined, {
            weekday: "long",
            year: "numeric",
            month: "long",
            day: "numeric"
        });
    }

    function parseDateToken(value) {
        if (typeof value !== "string") {
            return null;
        }
        const match = /^(\d{4})-(\d{2})-(\d{2})$/.exec(value.trim());
        if (!match) {
            return null;
        }

        const year = Number(match[1]);
        const month = Number(match[2]);
        const day = Number(match[3]);
        const parsed = new Date(year, month - 1, day);
        if (parsed.getFullYear() !== year || parsed.getMonth() !== month - 1 || parsed.getDate() !== day) {
            return null;
        }
        return parsed;
    }

    function isTodayDateToken(value) {
        return value === toDateToken(new Date());
    }

    function normalizeRunId(value) {
        if (value === null || value === undefined) {
            return "";
        }
        return String(value).trim();
    }

    function isTerminalRunStatus(status) {
        const normalized = String(status || "").toLowerCase();
        return normalized === STATUS_COMPLETED
            || normalized === STATUS_FAILED
            || normalized === "canceled"
            || normalized === "cancelled"
            || normalized === "interrupted"
            || normalized === STATUS_PAUSED
            || normalized === "idle"
            || normalized === "error";
    }

    function hasActiveLiveRun() {
        const runId = normalizeRunId(state.liveJobSummary?.id);
        if (!runId) {
            return false;
        }

        return !isTerminalRunStatus(state.liveJobSummary?.status);
    }

    function isHistoryTabActive() {
        const historyPane = el("history-content");
        return !!historyPane?.classList.contains("active");
    }

    function isAutoTagStatusTabActive() {
        const statusPane = el("autotag-status-content");
        return !!statusPane?.classList.contains("active");
    }

    function canShowLiveRunForSelectedDate() {
        if (!hasActiveLiveRun()) {
            return false;
        }

        if (!state.selectedDate) {
            return true;
        }

        return state.selectedDate === getLiveRunDateToken(state.liveJobSummary);
    }

    function getLiveRunDateToken(job) {
        const sourceDate = job?.startedAt || job?.finishedAt || null;
        const parsed = sourceDate ? new Date(sourceDate) : null;
        if (parsed && !Number.isNaN(parsed.getTime())) {
            return toDateToken(parsed);
        }
        return toDateToken(new Date());
    }

    function shouldFollowLiveRunInHistory() {
        return isHistoryTabActive() && !state.manualHistorySelection && hasActiveLiveRun();
    }

    function shouldResetManualHistorySelectionForLiveRun(job) {
        if (!state.manualHistorySelection || !isHistoryTabActive()) {
            return false;
        }

        if (!job?.id || !hasActiveLiveRun()) {
            return false;
        }

        if (!state.selectedRunId) {
            return true;
        }

        const selectedRunId = normalizeRunId(state.selectedRunId);
        const liveRunId = normalizeRunId(job.id);
        if (!selectedRunId || !liveRunId) {
            return false;
        }

        return selectedRunId === liveRunId;
    }

    function getRunsForDisplay(runs) {
        const archivedRuns = Array.isArray(runs) ? runs : [];
        if (!canShowLiveRunForSelectedDate()) {
            return archivedRuns;
        }

        const liveRunId = normalizeRunId(state.liveJobSummary?.id);
        if (!liveRunId) {
            return archivedRuns;
        }

        if (archivedRuns.some((run) => normalizeRunId(run?.id) === liveRunId)) {
            return archivedRuns;
        }

        return [state.liveJobSummary, ...archivedRuns];
    }

    function toDateToken(date) {
        if (!(date instanceof Date) || Number.isNaN(date.getTime())) {
            return "";
        }
        const year = date.getFullYear();
        const month = String(date.getMonth() + 1).padStart(2, "0");
        const day = String(date.getDate()).padStart(2, "0");
        return `${year}-${month}-${day}`;
    }

    async function fetchJson(url) {
        const response = await fetch(url, {
            cache: "no-store",
            headers: {
                "Cache-Control": "no-cache",
                Pragma: "no-cache"
            }
        });
        if (!response.ok) {
            const error = new Error(`Request failed: ${response.status}`);
            error.status = response.status;
            throw error;
        }
        return response.json();
    }

    function updateLiveMetadata(job) {
        const logLines = normalizeLogLines(job?.logs);
        setText("autotag-runtime", formatDuration(job?.startedAt, job?.finishedAt));
        setText("autotag-exit-code", job?.exitCode ?? "--");
        setText("autotag-platform", job?.currentPlatform || "--");
        setText("autotag-last-track", toFileName(job?.lastStatus?.status?.path));
        setText("autotag-last-result", job?.lastStatus?.status?.status || "--");
        const accuracy = job?.lastStatus?.status?.accuracy;
        setText("autotag-last-accuracy", typeof accuracy === "number" ? accuracy.toFixed(2) : "--");
        setText("autotag-ok-count", String(job?.okCount ?? 0));
        setText("autotag-error-count", String(job?.errorCount ?? 0));
        setText("autotag-review-count", String(job?.reviewCount ?? 0));
        setText("autotag-skipped-count", String(job?.skippedCount ?? 0));
        updateEnhancementMetadata(job);

        const lastLogEl = el("autotag-last-log");
        if (lastLogEl) {
            if (logLines.length) {
                lastLogEl.textContent = stripAnsi(logLines.at(-1));
            } else if (job?.lastLogLine) {
                lastLogEl.textContent = stripAnsi(job.lastLogLine);
            } else if (!job) {
                lastLogEl.textContent = "No recent log lines.";
            }
        }

        if (job?.rootPath) {
            state.liveJobPath = job.rootPath;
        }
    }

    function findLastStatusEntry(statusHistory) {
        if (!Array.isArray(statusHistory) || !statusHistory.length) {
            return null;
        }
        return statusHistory.at(-1) || null;
    }

    function renderStatusPanelForArchive(summary, archive) {
        if (!summary) {
            return;
        }

        const lastEntry = findLastStatusEntry(archive?.statusHistory);
        const lastStatus = lastEntry?.status?.status || {};
        const lastPlatform = lastEntry?.status?.platform || "--";
        const logs = Array.isArray(archive?.logs) ? archive.logs : [];

        updateStatus(summary.id, summary.status || "waiting");
        setText("autotag-runtime", formatDuration(summary.startedAt, summary.finishedAt));
        setText("autotag-exit-code", summary.exitCode ?? "--");
        setText("autotag-platform", lastPlatform);
        setText("autotag-last-track", toFileName(lastStatus.path));
        setText("autotag-last-result", lastStatus.status || "--");
        setText("autotag-last-accuracy", typeof lastStatus.accuracy === "number" ? lastStatus.accuracy.toFixed(2) : "--");
        setText("autotag-ok-count", String(summary.okCount ?? 0));
        setText("autotag-error-count", String(summary.errorCount ?? 0));
        setText("autotag-review-count", String(summary.reviewCount ?? 0));
        setText("autotag-skipped-count", String(summary.skippedCount ?? 0));
        updateEnhancementMetadata(summary);
        setText("autotag-last-log", logs.length ? stripAnsi(logs[logs.length - 1]) : "No recent log lines.");
        updateLogs(logs);
        updateProgressBar({
            status: summary.status,
            progress: typeof summary.progress === "number" ? summary.progress : null
        });
    }

    function updateProgressBar(job) {
        const bar = el("autotag-progress-bar");
        if (!bar) {
            return;
        }

        bar.className = "progress-bar";
        bar.style.width = "0%";

        const status = job?.status;
        const progress = typeof job?.progress === "number" ? Math.max(0, Math.min(1, job.progress)) : null;

        if (status === STATUS_RUNNING) {
            bar.classList.add("bg-info", "progress-bar-striped", "progress-bar-animated");
            bar.style.width = progress === null ? "100%" : `${Math.round(progress * 100)}%`;
        } else if (status === STATUS_COMPLETED) {
            bar.classList.add("bg-success");
            bar.style.width = "100%";
        } else if (status === STATUS_FAILED) {
            bar.classList.add("bg-danger");
            bar.style.width = "100%";
        } else if (status) {
            bar.classList.add("bg-secondary");
        }
    }

    function updateStatus(jobId, stateText) {
        if (!hasStatusUI()) {
            return;
        }
        setText("autotag-job", jobId || "Idle");
        setText("autotag-state", stateText || "waiting");
        setText("autotag-updated", new Date().toLocaleTimeString());
    }

    function updateLogs(logs) {
        if (!hasStatusUI()) {
            return;
        }
        const logLines = normalizeLogLines(logs);
        const text = logLines.length
            ? logLines.map(stripAnsi).join("\n")
            : "No AutoTag logs yet.";
        setText("autotag-log", text);
    }

    function updateFilterCountsFromHistory() {
        const statuses = (Array.isArray(state.historyStatus) ? state.historyStatus : [])
            .filter((entry) => !isFolderUniformityHistoryRow(entry));
        let ok = 0;
        let error = 0;
        let review = 0;
        let skipped = 0;

        statuses.forEach((entry) => {
            const result = String(entry?.status?.status?.status || "").toLowerCase();
            if (result === STATUS_OK || result === STATUS_TAGGED) {
                ok += 1;
            } else if (result === STATUS_ERROR) {
                error += 1;
            } else if (result === STATUS_REVIEW) {
                review += 1;
            } else if (result === STATUS_SKIPPED) {
                skipped += 1;
            }
        });

        const summaryReview = Number(
            state.selectedRunSummary?.reviewCount
            ?? state.liveJobSummary?.reviewCount
            ?? 0);
        if (review < summaryReview) {
            review = summaryReview;
        }

        setText("autotag-filter-ok-count", String(ok));
        setText("autotag-filter-error-count", String(error));
        setText("autotag-filter-review-count", String(review));
        setText("autotag-filter-skipped-count", String(skipped));
    }

    function renderFilteredHistory() {
        const tableBody = el("autotag-status-table");
        if (!tableBody) {
            return;
        }

        const allRows = Array.isArray(state.historyStatus) ? state.historyStatus : [];
        renderLyricsCards(allRows.filter(isSidecarHistoryRow));
        renderFolderUniformityActivity(allRows.filter(isFolderUniformityHistoryRow));

        let filteredRows = allRows.filter((entry) =>
            !isSidecarHistoryRow(entry) && !isFolderUniformityHistoryRow(entry));
        if (state.currentFilter !== "all") {
            filteredRows = filteredRows.filter((entry) => {
                const result = String(entry?.status?.status?.status || "").toLowerCase();
                if (state.currentFilter === STATUS_OK) {
                    return result === STATUS_OK || result === STATUS_TAGGED;
                }
                return result === state.currentFilter;
            });
        }

        if (!state.selectedRunId) {
            const message = state.runSelectionMessage || "Select a run to load full AutoTag history.";
            tableBody.innerHTML = `<tr><td colspan="6">${escapeHtml(message)}</td></tr>`;
            return;
        }

        if (!filteredRows.length) {
            const message = state.currentFilter === "all"
                ? "No status history recorded for this run."
                : `No ${state.currentFilter} entries found for this run.`;
            tableBody.innerHTML = `<tr><td colspan="6">${message}</td></tr>`;
            return;
        }

        tableBody.innerHTML = filteredRows.map((entry) => {
            const status = entry?.status || {};
            const inner = status.status || {};
            const time = entry?.timestamp ? new Date(entry.timestamp).toLocaleTimeString() : "--";
            const platform = status.platform || "--";
            const platformLabel = formatEnhancementFeature(platform);
            const result = inner.status || "--";
            const resultNormalized = String(result).toLowerCase();
            const statusClass = getStatusClass(result);
            const accuracy = typeof inner.accuracy === "number"
                ? inner.accuracy.toFixed(2)
                : (typeof status.progress === "number"
                    ? `${Math.round(Math.max(0, Math.min(1, status.progress)) * 100)}%`
                    : "--");
            const displayPath = inner.reviewDestinationPath || inner.path;
            const track = toFileName(displayPath);
            const usedShazam = inner.usedShazam ? '<i class="fas fa-music ms-1" title="Identified with Shazam"></i>' : "";
            const message = inner.message ? ` <span class="text-muted" title="${escapeHtml(inner.message)}">(${escapeHtml(inner.message)})</span>` : "";
            const encodedPath = inner.path ? encodeURIComponent(inner.path) : "";
            const encodedPlatform = platform && platform !== "--" ? encodeURIComponent(platform) : "";
            const canDiff = inner.path
                && encodedPlatform
                && (resultNormalized === STATUS_TAGGED || resultNormalized === STATUS_OK || resultNormalized === STATUS_REVIEW);
            const diffButton = canDiff
                ? `<button type="button" class="action-btn action-btn-sm autotag-diff-btn" data-path="${encodedPath}" data-platform="${encodedPlatform}">Diff</button>`
                : '<span class="text-muted">--</span>';
            const trackTitle = inner.reviewDestinationPath
                ? `${inner.path || ""} → ${inner.reviewDestinationPath}`
                : (inner.path || "");
            return `<tr>
                <td data-label="Time">${escapeHtml(time)}</td>
                <td data-label="Platform">${escapeHtml(platformLabel)}</td>
                <td data-label="Status" class="${statusClass}">${escapeHtml(result)}${usedShazam}${message}</td>
                <td data-label="Accuracy">${escapeHtml(accuracy)}</td>
                <td data-label="Track" title="${escapeHtml(trackTitle)}">${escapeHtml(track)}</td>
                <td data-label="Diff">${diffButton}</td>
            </tr>`;
        }).join("");
    }

    function isSidecarHistoryRow(entry) {
        return isSidecarPlatform(entry?.status?.platform);
    }

    function isFolderUniformityHistoryRow(entry) {
        return String(entry?.status?.platform || "").trim().toLowerCase() === "folder-uniformity";
    }

    function normalizeFolderUniformityPath(value) {
        return String(value || "").replaceAll("\\", "/").replace(/\/+$/g, "");
    }

    function folderUniformityPathParts(path, rootPath) {
        const normalizedPath = normalizeFolderUniformityPath(path);
        const normalizedRoot = normalizeFolderUniformityPath(rootPath);
        if (!normalizedPath || !/\.[a-z0-9]{2,5}$/i.test(normalizedPath)) {
            return null;
        }

        if (normalizedRoot
            && normalizedPath.toLowerCase().startsWith(`${normalizedRoot.toLowerCase()}/`)) {
            const relativeParts = normalizedPath.slice(normalizedRoot.length + 1).split("/").filter(Boolean);
            if (relativeParts.length >= 3) {
                return {
                    artistName: relativeParts[0],
                    albumName: relativeParts[1],
                    artistPath: `${normalizedRoot}/${relativeParts[0]}`,
                    albumPath: `${normalizedRoot}/${relativeParts[0]}/${relativeParts[1]}`,
                    filePath: normalizedPath
                };
            }
        }

        const pathParts = normalizedPath.split("/").filter(Boolean);
        if (pathParts.length < 3) {
            return null;
        }
        const albumName = pathParts[pathParts.length - 2];
        const artistName = pathParts[pathParts.length - 3];
        const albumPath = normalizedPath.slice(0, normalizedPath.lastIndexOf("/"));
        const artistPath = albumPath.slice(0, albumPath.lastIndexOf("/"));
        return { artistName, albumName, artistPath, albumPath, filePath: normalizedPath };
    }

    function folderUniformityStatusMeta(value) {
        const normalized = String(value || "").trim().toLowerCase();
        if (normalized === STATUS_OK || normalized === STATUS_TAGGED || normalized === STATUS_COMPLETED) {
            return { key: "completed", label: "Completed", icon: "fa-check" };
        }
        if (normalized === STATUS_TAGGING || normalized === STATUS_RUNNING) {
            return { key: "processing", label: "Processing", icon: "fa-spinner" };
        }
        if (normalized === STATUS_SKIPPED) {
            return { key: "skipped", label: "Skipped", icon: "fa-forward" };
        }
        if (normalized === STATUS_ERROR || normalized === STATUS_FAILED) {
            return { key: "failed", label: "Failed", icon: "fa-times" };
        }
        return { key: "queued", label: "Queued", icon: "fa-clock" };
    }

    function resolveFolderUniformityAlbumStatus(items) {
        const states = items.map((item) => item.status.key);
        if (states.includes("failed")) {
            return folderUniformityStatusMeta(STATUS_FAILED);
        }
        if (states.includes("processing")) {
            return folderUniformityStatusMeta(STATUS_RUNNING);
        }
        if (states.every((state) => state === "completed")) {
            return folderUniformityStatusMeta(STATUS_COMPLETED);
        }
        if (states.every((state) => state === "skipped")) {
            return folderUniformityStatusMeta(STATUS_SKIPPED);
        }
        return folderUniformityStatusMeta("queued");
    }

    function buildFolderUniformityArtistGroups(rows, rootPath) {
        const latestByPath = new Map();
        for (const entry of rows) {
            const inner = entry?.status?.status || {};
            const path = normalizeFolderUniformityPath(inner.destinationPath || inner.path || inner.sourcePath);
            const identityPath = normalizeFolderUniformityPath(inner.sourcePath || path);
            if (path && identityPath && !latestByPath.has(identityPath.toLowerCase())) {
                latestByPath.set(identityPath.toLowerCase(), entry);
            }
        }

        const artists = new Map();
        for (const entry of latestByPath.values()) {
            const wrapper = entry?.status || {};
            const inner = wrapper.status || {};
            const pathInfo = folderUniformityPathParts(inner.destinationPath || inner.path || inner.sourcePath, rootPath);
            if (!pathInfo) {
                continue;
            }
            if (inner.sourceArtist) {
                pathInfo.artistName = inner.sourceArtist;
            }
            if (inner.sourceAlbum) {
                pathInfo.albumName = inner.sourceAlbum;
            }
            const artistKey = pathInfo.artistPath.toLowerCase();
            const albumKey = pathInfo.albumPath.toLowerCase();
            if (!artists.has(artistKey)) {
                artists.set(artistKey, {
                    name: pathInfo.artistName,
                    path: pathInfo.artistPath,
                    imageUrl: inner.artistImageUrl || "",
                    albums: new Map()
                });
            }
            const artist = artists.get(artistKey);
            if (!artist.albums.has(albumKey)) {
                artist.albums.set(albumKey, {
                    name: pathInfo.albumName,
                    path: pathInfo.albumPath,
                    imageUrl: inner.albumImageUrl || "",
                    items: []
                });
            }
            artist.albums.get(albumKey).items.push({
                path: pathInfo.filePath,
                itemKind: inner.itemKind || "file",
                operation: inner.operationKind
                    ? `${inner.operationKind}${inner.sourcePath && inner.destinationPath && inner.sourcePath !== inner.destinationPath ? `: ${inner.sourcePath} → ${inner.destinationPath}` : ""}`
                    : inner.message || "Folder Uniformity update",
                status: folderUniformityStatusMeta(inner.status),
                progress: typeof wrapper.progress === "number"
                    ? `${Math.round(Math.max(0, Math.min(1, wrapper.progress)) * 100)}%`
                    : "--",
                timestamp: entry?.timestamp || null,
                time: entry?.timestamp ? new Date(entry.timestamp).toLocaleTimeString() : "--"
            });
        }

        return Array.from(artists.values())
            .map((artist) => ({
                ...artist,
                albums: Array.from(artist.albums.values())
                    .map((album) => ({
                        ...album,
                        status: resolveFolderUniformityAlbumStatus(album.items),
                        latest: album.items[0]
                    }))
                    .sort((left, right) => left.name.localeCompare(right.name))
            }))
            .sort((left, right) => left.name.localeCompare(right.name));
    }

    function folderUniformityArtMarkup(url, kind, label) {
        const icon = kind === "artist" ? "fa-user" : "fa-compact-disc";
        const image = url
            ? `<img src="${escapeHtml(url)}" alt="" loading="lazy" onerror="this.remove()" />`
            : "";
        return `<span class="autotag-folder-uniformity-art is-${kind}" title="${escapeHtml(label)}"><i class="fas ${icon}"></i>${image}</span>`;
    }

    function folderUniformityStatusPill(status) {
        return `<span class="autotag-folder-uniformity-status-pill is-${status.key}"><i class="fas ${status.icon}"></i>${escapeHtml(status.label)}</span>`;
    }

    function renderFolderUniformityActivity(rows) {
        const container = el("autotag-folder-uniformity-artist-list");
        if (!container) {
            return;
        }

        const activityRows = Array.isArray(rows) ? rows : [];
        if (!state.selectedRunId || activityRows.length === 0) {
            container.replaceChildren();
            return;
        }

        const hasRecordedDetail = activityRows.some((entry) => {
            const inner = entry?.status?.status || {};
            return Boolean(inner.path || inner.message);
        });
        const artists = buildFolderUniformityArtistGroups(
            activityRows,
            state.selectedRunSummary?.rootPath);
        if (!artists.length) {
            container.replaceChildren();
            setText(
                "autotag-folder-uniformity-state",
                hasRecordedDetail
                    ? "Folder Uniformity run-level updates were recorded, but no artist or album file paths were available."
                    : "No Folder Uniformity artist or album updates were recorded for this run.");
            return;
        }

        const albumCount = artists.reduce((total, artist) => total + artist.albums.length, 0);
        setText(
            "autotag-folder-uniformity-state",
            `${artists.length} artist${artists.length === 1 ? "" : "s"} and ${albumCount} album${albumCount === 1 ? "" : "s"} processed in this run. Expand an artist or album to view recorded file details.`);
        container.innerHTML = artists.map((artist, artistIndex) => {
            const artistArtUrl = artist.imageUrl || "";
            const albums = artist.albums.map((album) => {
                const albumArtUrl = album.imageUrl || "";
                const latest = album.latest || {};
                const files = album.items.map((item) => `<div class="autotag-folder-uniformity-file">
                    <div class="autotag-folder-uniformity-file-path">${escapeHtml(item.path)}</div>
                    <div>${folderUniformityStatusPill(item.status)}</div>
                    <div class="autotag-folder-uniformity-operation" title="${escapeHtml(item.operation)}">${escapeHtml(item.operation)}</div>
                    <div class="autotag-folder-uniformity-time">${escapeHtml(item.progress)}</div>
                </div>`).join("");
                return `<details class="autotag-folder-uniformity-album">
                    <summary class="autotag-folder-uniformity-album-summary">
                        <div class="autotag-folder-uniformity-album-identity">
                            ${folderUniformityArtMarkup(albumArtUrl, "album", album.name)}
                            <span class="autotag-folder-uniformity-album-title" title="${escapeHtml(album.name)}">${escapeHtml(album.name)}</span>
                        </div>
                        <div>${folderUniformityStatusPill(album.status)}</div>
                        <div class="autotag-folder-uniformity-operation" title="${escapeHtml(latest.operation || "")}">${escapeHtml(latest.operation || "--")}</div>
                        <div class="autotag-folder-uniformity-time">${escapeHtml(latest.time || "--")}</div>
                        <div class="autotag-folder-uniformity-menu"><i class="fas fa-ellipsis-h"></i></div>
                    </summary>
                    <div class="autotag-folder-uniformity-files">${files}</div>
                </details>`;
            }).join("");
            return `<details class="autotag-folder-uniformity-artist" role="listitem" ${artistIndex === 0 ? "open" : ""}>
                <summary class="autotag-folder-uniformity-artist-summary">
                    <i class="fas fa-chevron-right autotag-folder-uniformity-chevron"></i>
                    ${folderUniformityArtMarkup(artistArtUrl, "artist", artist.name)}
                    <div class="autotag-folder-uniformity-name">${escapeHtml(artist.name)}<small>${artist.albums.length} album${artist.albums.length === 1 ? "" : "s"}</small></div>
                </summary>
                <div class="autotag-folder-uniformity-albums">
                    <div class="autotag-folder-uniformity-album-columns" aria-hidden="true">
                        <div>Album</div><div>Status</div><div>Last operation</div><div>Time</div><div></div>
                    </div>
                    ${albums}
                </div>
            </details>`;
        }).join("");
    }

    function lyricsBadgeMarkup(kind) {
        const normalized = String(kind || "").toLowerCase();
        if (normalized === "ttml" || normalized === "time-synced") {
            return '<span class="badge badge-lyrics-timesynced">Word Synced Lyrics</span>';
        }
        if (normalized === "enhanced" || normalized === "enhanced-synchronized") {
            return '<span class="badge badge-lyrics-enhanced">Enhanced lyrics</span>';
        }
        if (normalized === "synced") {
            return '<span class="badge badge-lyrics-synced">Synced lyrics</span>';
        }
        return '<span class="badge badge-lyrics-unsynced">Unsynced lyrics</span>';
    }

    function artworkBadgeMarkup(kind) {
        const normalized = String(kind || "").toLowerCase();
        if (normalized !== "animated-artwork") {
            return "";
        }

        return '<span class="badge badge-artwork-animated ms-1">Animated Artwork</span>';
    }

    function sidecarFolderFromPath(filePath) {
        const value = String(filePath || "");
        const slash = Math.max(value.lastIndexOf("/"), value.lastIndexOf("\\"));
        return slash > 0 ? value.slice(0, slash) : "";
    }

    function sidecarCoverUrlFromPath(filePath, fileName) {
        const folder = sidecarFolderFromPath(filePath);
        if (!folder) {
            return "";
        }

        return `/api/library/image?path=${encodeURIComponent(`${folder}/${fileName}`)}&size=240`;
    }

    function resolveSidecarCoverUrl(inner) {
        if (inner?.lyricsCoverUrl) {
            return String(inner.lyricsCoverUrl);
        }

        return sidecarCoverUrlFromPath(inner?.path, "cover.jpg");
    }

    function sidecarCoverPlaceholder() {
        return '<div class="lyrics-row-art lyrics-row-art-empty"><i class="fas fa-music"></i></div>';
    }

    function sidecarCoverMarkup(inner) {
        const cover = resolveSidecarCoverUrl(inner);
        if (!cover) {
            return sidecarCoverPlaceholder();
        }

        const fallback = inner?.lyricsCoverUrl ? "" : sidecarCoverUrlFromPath(inner?.path, "folder.jpg");
        return `<img class="lyrics-row-art" src="${escapeHtml(cover)}" alt="" loading="lazy" data-fallback="${escapeHtml(fallback)}" onerror="window.deezSidecarCoverError && window.deezSidecarCoverError(this)" />`;
    }

    window.deezSidecarCoverError = function deezSidecarCoverError(img) {
        if (!(img instanceof HTMLImageElement)) {
            return;
        }

        const fallback = img.dataset.fallback || "";
        if (fallback && img.src !== fallback && img.dataset.fallbackTried !== "1") {
            img.dataset.fallbackTried = "1";
            img.src = fallback;
            return;
        }

        const placeholder = document.createElement("div");
        placeholder.className = "lyrics-row-art lyrics-row-art-empty";
        placeholder.innerHTML = '<i class="fas fa-music"></i>';
        img.replaceWith(placeholder);
    };

    // Phase progress records are emitted against the library folder root
    // ("cover maintenance starting…", "Fetching cover artwork for batch…",
    // "Sidecars finished…"). They are run-level progress, not sidecar items.
    function isSidecarPhaseHeartbeat(inner) {
        const message = String(inner?.message || "").toLowerCase();
        if (message.startsWith("cover maintenance starting")
            || message.startsWith("fetching cover artwork")
            || message.startsWith("sidecars finished")) {
            return true;
        }

        const title = String(inner?.sourceTitle || "").trim();
        const trackId = Number(inner?.lyricsTrackId);
        const path = String(inner?.path || "").trim();
        const looksLikeAudio = /\.(flac|mp3|m4a|aac|wav|aiff|alac|ogg|opus|wma)$/i.test(path);
        return !title
            && !(Number.isFinite(trackId) && trackId > 0)
            && !looksLikeAudio;
    }

    function sidecarTrackId(inner) {
        const explicitId = Number(inner?.lyricsTrackId);
        if (Number.isFinite(explicitId) && explicitId > 0) {
            return String(explicitId);
        }
        const path = String(inner?.path || "");
        const trackIdMatch = path.match(/^track\s+(\d+)$/i);
        return trackIdMatch ? trackIdMatch[1] : "";
    }

    // Collapse the per-track progress records (fetching + result) of one sidecar
    // workflow item into a single card that updates in place, so a normal user
    // sees one row per track — fetching is a transient activity line, not a
    // leftover card or a permanent Fetching column.
    function sidecarRowKey(inner, pathToTrackId) {
        const trackId = sidecarTrackId(inner);
        if (trackId) {
            return `tid:${trackId}`;
        }
        const path = String(inner?.path || "").toLowerCase();
        const mapped = path && pathToTrackId ? pathToTrackId.get(path) : "";
        if (mapped) {
            return `tid:${mapped}`;
        }
        return `path:${path}`;
    }

    function isSidecarFetchingRecord(inner) {
        if (isSidecarPhaseHeartbeat(inner)) {
            return false;
        }
        return String(inner?.activityState || "").toLowerCase() === "fetchingsidecars";
    }

    function sidecarEntryTimestamp(entry) {
        const parsed = Date.parse(entry?.timestamp || "");
        return Number.isFinite(parsed) ? parsed : 0;
    }

    // History is reversed newest-first for the tags table. Sidecar cards must
    // not trust array order: sort each group by timestamp so "newest" is the
    // latest event, not the first file's original fetching line.
    function sortSidecarGroupByTimestamp(group) {
        return (group || []).map((entry, index) => ({ entry, index }))
            .sort((left, right) => {
                const delta = sidecarEntryTimestamp(left.entry) - sidecarEntryTimestamp(right.entry);
                if (delta !== 0) {
                    return delta;
                }
                // historyStatus is newest-first; a later index is older.
                return right.index - left.index;
            })
            .map((item) => item.entry);
    }

    function newestSidecarEntry(group) {
        const sorted = sortSidecarGroupByTimestamp(group);
        return sorted.length ? sorted[sorted.length - 1] : null;
    }

    function resolveSidecarFetchingActivity(group) {
        // Same rule as downloads: activity exists only while this item is the
        // one currently running. A result (or the next file) replaces fetching
        // and the line must disappear.
        if (!group.length) {
            return "";
        }
        const newest = newestSidecarEntry(group);
        const inner = newest?.status?.status || {};
        if (!isSidecarFetchingRecord(inner)) {
            return "";
        }
        return String(inner.message || "");
    }

    function findActiveSidecarKey(filtered, pathToTrackId, groups) {
        const chronological = sortSidecarGroupByTimestamp(filtered);
        if (!chronological.length) {
            return "";
        }

        const newestOverall = chronological[chronological.length - 1];
        if (!isSidecarFetchingRecord(newestOverall?.status?.status || {})) {
            return "";
        }

        for (let index = chronological.length - 1; index >= 0; index -= 1) {
            const inner = chronological[index]?.status?.status || {};
            if (!isSidecarFetchingRecord(inner)) {
                continue;
            }
            const key = sidecarRowKey(inner, pathToTrackId);
            const group = groups.get(key);
            if (!group || !group.length) {
                continue;
            }
            const newest = newestSidecarEntry(group);
            if (isSidecarFetchingRecord(newest?.status?.status || {})) {
                return key;
            }
        }
        return "";
    }

    function mergeSidecarRows(rows) {
        const filtered = [];
        const pathToTrackId = new Map();
        (rows || []).forEach((entry) => {
            const inner = entry?.status?.status || {};
            if (isSidecarPhaseHeartbeat(inner)) {
                return;
            }
            filtered.push(entry);
            const trackId = sidecarTrackId(inner);
            const path = String(inner?.path || "").toLowerCase();
            if (trackId && path && !/^track\s+\d+$/i.test(path)) {
                pathToTrackId.set(path, trackId);
            }
        });

        const groups = new Map();
        filtered.forEach((entry) => {
            const inner = entry?.status?.status || {};
            const key = sidecarRowKey(inner, pathToTrackId);
            if (!groups.has(key)) {
                groups.set(key, []);
            }
            groups.get(key).push(entry);
        });
        const activeKey = findActiveSidecarKey(filtered, pathToTrackId, groups);
        return Array.from(groups.entries()).map(([key, group]) => {
            const sorted = sortSidecarGroupByTimestamp(group);
            const display = [...sorted].reverse().find((entry) => !isSidecarFetchingRecord(entry?.status?.status || {}))
                || sorted[sorted.length - 1]
                || group[0];
            const keptInner = display?.status?.status || {};
            const settled = sorted.filter((entry) => !isSidecarFetchingRecord(entry?.status?.status || {}));
            const badgeSources = settled.length ? settled : [display];
            const lyricsBadges = new Set();
            const artworkBadges = new Set();
            for (const entry of badgeSources) {
                const other = entry?.status?.status || {};
                (Array.isArray(other.lyricsBadges) ? other.lyricsBadges : []).forEach((badge) => lyricsBadges.add(badge));
                (Array.isArray(other.artworkBadges) ? other.artworkBadges : []).forEach((badge) => artworkBadges.add(badge));
            }
            for (const entry of group) {
                const other = entry?.status?.status || {};
                if (!keptInner.sourceTitle && other.sourceTitle) {
                    keptInner.sourceTitle = other.sourceTitle;
                    keptInner.sourceArtist = keptInner.sourceArtist || other.sourceArtist || "";
                }
                keptInner.sourceArtist = keptInner.sourceArtist || other.sourceArtist || "";
                keptInner.lyricsCoverUrl = keptInner.lyricsCoverUrl || other.lyricsCoverUrl;
                if (!keptInner.path && other.path) {
                    keptInner.path = other.path;
                }
            }
            keptInner.lyricsBadges = Array.from(lyricsBadges);
            keptInner.artworkBadges = Array.from(artworkBadges);
            return {
                entry: display,
                activity: key === activeKey ? resolveSidecarFetchingActivity(group) : ""
            };
        });
    }

    function renderLyricsCards(rows) {
        const container = el("autotag-lyrics-list");
        if (!container) {
            return;
        }

        const cards = mergeSidecarRows(rows || []);
        setText("autotag-lyrics-count", String(cards.length));
        if (!state.selectedRunId) {
            container.innerHTML = `<div class="autotag-run-empty">${escapeHtml(state.runSelectionMessage || "Select a run to load sidecar results.")}</div>`;
            return;
        }
        if (!cards.length) {
            container.innerHTML = '<div class="autotag-run-empty">No sidecar items were processed in this run.</div>';
            return;
        }

        container.innerHTML = cards.map((card, index) => {
            const entry = card.entry;
            const inner = entry?.status?.status || {};
            const title = String(inner.sourceTitle || "").trim() || "Unknown title";
            const artist = String(inner.sourceArtist || "").trim();
            const lyricsBadges = Array.isArray(inner.lyricsBadges) ? inner.lyricsBadges : [];
            const artworkBadges = Array.isArray(inner.artworkBadges) ? inner.artworkBadges : [];
            const art = sidecarCoverMarkup(inner);
            const artistHtml = artist ? `<div class="lyrics-row-artist">${escapeHtml(artist)}</div>` : "";
            const activityHtml = card.activity
                ? `<div class="task-activity">${escapeHtml(card.activity)}</div>`
                : "";
            const lyricsHtml = lyricsBadges.map(lyricsBadgeMarkup).join("");
            const artworkHtml = artworkBadges.map(artworkBadgeMarkup).join("");
            const badgeHtml = `${lyricsHtml}${artworkHtml}`;
            const badgesBlock = badgeHtml
                ? `<div class="lyrics-row-badges">${badgeHtml}</div>`
                : "";
            return `<div class="lyrics-row" title="${escapeHtml(inner.path || "")}">
                <div class="lyrics-row-index">${index + 1}</div>
                ${art}
                <div class="lyrics-row-main">
                    <div class="lyrics-row-title">${escapeHtml(title)}</div>
                    ${artistHtml}
                    ${activityHtml}
                </div>
                ${badgesBlock}
            </div>`;
        }).join("");
    }

    function setHistoryView(view) {
        const normalized = view === "sidecar" || view === "lyrics"
            ? "sidecar"
            : view === "folder-uniformity"
                ? "folder-uniformity"
                : "tags";
        state.historyView = normalized;
        document.querySelectorAll(".autotag-view-toggle button[data-view]").forEach((btn) => {
            const buttonView = btn.dataset.view === "lyrics" ? "sidecar" : btn.dataset.view;
            btn.classList.toggle("active", buttonView === state.historyView);
        });
        const tagsPanel = el("autotag-tags-panel");
        const lyricsPanel = el("autotag-lyrics-panel");
        const folderUniformityPanel = el("autotag-folder-uniformity-panel");
        if (tagsPanel) {
            tagsPanel.style.display = state.historyView === "tags" ? "" : "none";
        }
        if (lyricsPanel) {
            lyricsPanel.style.display = state.historyView === "sidecar" ? "" : "none";
        }
        if (folderUniformityPanel) {
            folderUniformityPanel.style.display = state.historyView === "folder-uniformity" ? "" : "none";
        }
    }

    function setFilter(filter) {
        state.currentFilter = filter;
        document.querySelectorAll(".autotag-filter-toolbar button[data-filter]").forEach((btn) => {
            btn.classList.toggle("active", btn.dataset.filter === filter);
        });
        renderFilteredHistory();
    }

    function renderFolderUniformityState(summary, archive) {
        const artistList = el("autotag-folder-uniformity-artist-list");
        artistList?.replaceChildren();

        if (!summary) {
            setText("autotag-folder-uniformity-state", "Select a run to load Folder Uniformity activity.");
            return;
        }

        const statusHistory = Array.isArray(archive?.statusHistory) ? archive.statusHistory : [];
        const selectedFeatures = Array.isArray(summary?.selectedEnhancementFeatures)
            ? summary.selectedEnhancementFeatures.map((value) => String(value || "").trim().toLowerCase())
            : [];
        const canonicalValues = [summary?.enhancementFeature, summary?.currentPhase, ...selectedFeatures];
        for (const entry of statusHistory) {
            canonicalValues.push(entry?.status?.platform);
        }
        const includesFolderUniformity = canonicalValues
            .some((value) => String(value || "").trim().toLowerCase() === "folder-uniformity");
        setText(
            "autotag-folder-uniformity-state",
            includesFolderUniformity
                ? "No Folder Uniformity artist or album updates were recorded for this run."
                : "The selected run did not include Folder Uniformity.");
    }

    function renderRunSummary(summary, archive) {
        if (summary) {
            state.runSelectionMessage = null;
        }
        state.selectedRunSummary = summary || null;

        setText("autotag-history-selected-date", state.selectedDate ? formatDate(state.selectedDate) : "--");
        renderFolderUniformityState(summary, archive);
        if (summary && archive) {
            renderStatusPanelForArchive(summary, archive);
        }
    }

    function buildSummaryFromLiveJob(job) {
        if (!job?.id) {
            return null;
        }

        let logCount = 0;
        if (typeof job.logCount === "number") {
            logCount = job.logCount;
        } else if (Array.isArray(job.logs)) {
            logCount = job.logs.length;
        }

        let statusEntryCount = 0;
        if (typeof job.statusEntryCount === "number") {
            statusEntryCount = job.statusEntryCount;
        } else if (Array.isArray(job.statusHistory)) {
            statusEntryCount = job.statusHistory.length;
        }

        return {
            id: job.id,
            status: job.status || STATUS_RUNNING,
            startedAt: job.startedAt || null,
            finishedAt: job.finishedAt || null,
            exitCode: job.exitCode ?? null,
            rootPath: job.rootPath || null,
            trigger: job.trigger || "manual",
            runIntent: job.runIntent || null,
            enhancementFeature: job.enhancementFeature || null,
            selectedEnhancementFeatures: Array.isArray(job.selectedEnhancementFeatures) ? job.selectedEnhancementFeatures : [],
            enhancementGroupId: job.enhancementGroupId || null,
            targetReason: job.targetReason || null,
            currentPhase: job.currentPhase || null,
            currentBatch: job.currentBatch ?? 0,
            batchCount: job.batchCount ?? 0,
            batchProcessed: job.batchProcessed ?? 0,
            batchSize: job.batchSize ?? 0,
            processedItems: job.processedItems ?? 0,
            totalItems: job.totalItems ?? 0,
            okCount: job.okCount ?? 0,
            errorCount: job.errorCount ?? 0,
            reviewCount: job.reviewCount ?? 0,
            skippedCount: job.skippedCount ?? 0,
            logCount,
            statusEntryCount,
            progress: typeof job.progress === "number" ? job.progress : null
        };
    }

    function isStaleRunDetailsRequest(requestId) {
        return requestId !== state.runDetailsRequestId;
    }

    async function fetchRunHistorySnapshot(runId, requestId) {
        const archive = await fetchJson(`/api/autotag/history/runs/${encodeURIComponent(runId)}`);
        if (isStaleRunDetailsRequest(requestId)) {
            return null;
        }

        const archivedStatusHistory = Array.isArray(archive?.statusHistory) ? archive.statusHistory : [];
        const expectedStatusCount = Number(archive?.summary?.statusEntryCount || 0);
        if (expectedStatusCount > archivedStatusHistory.length) {
            throw new Error(`Incomplete AutoTag history snapshot: expected ${expectedStatusCount}, received ${archivedStatusHistory.length}`);
        }

        return archive;
    }

    function resetRunSelection(message) {
        state.selectedRunId = null;
        state.historyStatus = [];
        state.runSelectionMessage = message || "Select a run to load full AutoTag history.";
        renderRunSummary(null, null);
        renderFilteredHistory();
        updateFilterCountsFromHistory();
    }

    async function loadRunDetails(runId) {
        if (!runId) {
            return false;
        }

        const requestId = ++state.runDetailsRequestId;
        const previousFolderUniformityState = el("autotag-folder-uniformity-state")?.textContent || "";
        setText("autotag-folder-uniformity-state", "Loading Folder Uniformity activity...");
        el("autotag-folder-uniformity-artist-list")?.replaceChildren();
        try {
            const archive = await fetchRunHistorySnapshot(runId, requestId);
            if (!archive || isStaleRunDetailsRequest(requestId)) {
                return false;
            }

            const archivedStatusHistory = Array.isArray(archive.statusHistory) ? archive.statusHistory : [];
            state.selectedRunId = archive?.summary?.id || runId;
            state.historyStatus = archivedStatusHistory.slice().reverse();
            state.lastHistoryDetailsFetchedAt = Date.now();
            renderRunSummary(archive?.summary || null, archive);
            updateFilterCountsFromHistory();
            renderFilteredHistory();
            highlightSelectedRun();
            return true;
        } catch (error) {
            if (!isStaleRunDetailsRequest(requestId)) {
                console.warn("Failed to load AutoTag run history; retaining the last successful snapshot", error);
                if (!Array.isArray(state.historyStatus) || state.historyStatus.length === 0) {
                    state.runSelectionMessage = "Failed to load the full AutoTag log. Retrying will not clear the selected run.";
                    setText("autotag-folder-uniformity-state", state.runSelectionMessage);
                    renderFilteredHistory();
                } else {
                    setText("autotag-folder-uniformity-state", previousFolderUniformityState);
                }
            }
            return false;
        }
    }

    function highlightSelectedRun() {
        document.querySelectorAll(".autotag-run-item[data-run-id]").forEach((button) => {
            button.classList.toggle("is-selected", button.dataset.runId === state.selectedRunId);
        });
    }

    function renderRunList(runs) {
        const list = el("autotag-history-run-list");
        if (!list) {
            return;
        }

        state.archivedRuns = Array.isArray(runs) ? runs : [];
        const runsForDisplay = getRunsForDisplay(state.archivedRuns);

        if (!runsForDisplay.length) {
            list.innerHTML = '<div class="autotag-run-empty">No AutoTag runs were saved on this date.</div>';
            return runsForDisplay;
        }

        list.innerHTML = runsForDisplay.map((run) => {
            const started = run?.startedAt ? new Date(run.startedAt).toLocaleTimeString() : "--";
            const duration = formatDuration(run?.startedAt, run?.finishedAt);
            const path = run?.rootPath || "--";
            const operation = formatEnhancementFeature(run?.enhancementFeature || run?.runIntent);
            const liveBadge = hasActiveLiveRun() && normalizeRunId(run?.id) === normalizeRunId(state.liveJobSummary?.id)
                ? '<span class="badge bg-info text-dark">Live</span>'
                : "";
            const resumable = ["paused", "interrupted"].includes(String(run?.status || "").trim().toLowerCase());
            const actionButtons = resumable
                ? `<button type="button" class="btn btn-sm btn-primary" data-run-action="resume" data-run-id="${escapeHtml(run.id)}">Resume</button>
                    <button type="button" class="btn btn-sm btn-outline-secondary" data-run-action="cancel" data-run-id="${escapeHtml(run.id)}">Cancel</button>`
                : "";
            return `<div role="button" tabindex="0" class="autotag-run-item" data-run-id="${escapeHtml(run.id)}">
                <strong>${escapeHtml(started)} · ${escapeHtml(run.status || "--")} ${liveBadge}</strong>
                <div class="autotag-run-item-meta">
                    <span>${escapeHtml(duration)}</span>
                    <span>${escapeHtml(run.trigger || "manual")}</span>
                    <span>${escapeHtml(operation)}</span>
                    <span>${escapeHtml(`logs ${run.logCount ?? 0}`)}</span>
                </div>
                <div class="autotag-run-item-path" style="display:flex;align-items:center;gap:8px;">
                    <span style="flex:1;min-width:0;overflow:hidden;text-overflow:ellipsis;" title="${escapeHtml(run.id)}">${escapeHtml(`job ${run.id}`)}</span>${actionButtons}
                </div>
                <div class="autotag-run-item-path">${escapeHtml(path)}</div>
            </div>`;
        }).join("");

        highlightSelectedRun();
        return runsForDisplay;
    }

    async function loadRunsForDate(date, options = {}) {
        const requestId = ++state.runsRequestId;
        state.selectedDate = date;
        if (options.manual === true) {
            state.manualHistorySelection = true;
        }
        setText("autotag-history-selected-date", formatDate(date));
        try {
            const payload = await fetchJson(`/api/autotag/history/runs?date=${encodeURIComponent(date)}`);
            if (requestId !== state.runsRequestId) {
                return;
            }
            const runsForDisplay = renderRunList(payload?.runs || []);
            highlightSelectedDay();
            const selectedRun = runsForDisplay.find((run) => normalizeRunId(run?.id) === normalizeRunId(state.selectedRunId));
            if (selectedRun) {
                highlightSelectedRun();
                return;
            }

            if (options.preserveSelection === true && state.selectedRunId) {
                return;
            }

            if (runsForDisplay.length > 0) {
                await loadRunDetails(runsForDisplay[0].id);
                return;
            }

            if (options.manual === true) {
                resetRunSelection("No AutoTag log was saved on this date.");
            } else if (!state.selectedRunId) {
                state.runSelectionMessage = "No AutoTag log was saved on this date.";
                renderFilteredHistory();
                updateFilterCountsFromHistory();
            }
        } catch (error) {
            if (requestId !== state.runsRequestId) {
                return;
            }
            console.warn("Failed to load AutoTag runs for date", error);
            const list = el("autotag-history-run-list");
            if (list) {
                list.innerHTML = '<div class="autotag-run-empty">Failed to load AutoTag runs for this date.</div>';
            }
            if (!Array.isArray(state.historyStatus) || state.historyStatus.length === 0) {
                state.runSelectionMessage = "Failed to load the full AutoTag log.";
                renderFilteredHistory();
            }
        }
    }

    function highlightSelectedDay() {
        document.querySelectorAll(".autotag-calendar-day[data-date]").forEach((button) => {
            button.classList.toggle("is-selected", button.dataset.date === state.selectedDate);
        });
    }

    function renderCalendar(days) {
        const container = el("autotag-history-calendar");
        if (!container) {
            return;
        }

        const firstDay = new Date(state.calendarMonth.getFullYear(), state.calendarMonth.getMonth(), 1);
        const lastDay = new Date(state.calendarMonth.getFullYear(), state.calendarMonth.getMonth() + 1, 0);
        const counts = new Map((Array.isArray(days) ? days : []).map((day) => [day.date, day]));
        const fragments = [];

        weekDays.forEach((day) => {
            fragments.push(`<div class="autotag-calendar-weekday">${escapeHtml(day)}</div>`);
        });

        for (let index = 0; index < firstDay.getDay(); index += 1) {
            fragments.push('<div class="autotag-calendar-day is-empty" aria-hidden="true"></div>');
        }

        const todayToken = toDateToken(new Date());
        for (let dayNumber = 1; dayNumber <= lastDay.getDate(); dayNumber += 1) {
            const current = new Date(state.calendarMonth.getFullYear(), state.calendarMonth.getMonth(), dayNumber);
            const token = toDateToken(current);
            const info = counts.get(token);
            const classes = ["autotag-calendar-day"];
            if (token === todayToken) {
                classes.push("is-today");
            }
            if (token === state.selectedDate) {
                classes.push("is-selected");
            }

            let runCountLabel = "";
            if (info?.runCount) {
                const runSuffix = info.runCount === 1 ? "" : "s";
                runCountLabel = `${info.runCount} run${runSuffix}`;
            }
            fragments.push(`<button type="button" class="${classes.join(" ")}" data-date="${token}">
                <span class="autotag-calendar-day-number">${dayNumber}</span>
                <span class="autotag-calendar-day-count">${runCountLabel}</span>
            </button>`);
        }

        container.innerHTML = fragments.join("");
        setText("autotag-history-month-label", state.calendarMonth.toLocaleDateString(undefined, {
            month: "long",
            year: "numeric"
        }));
    }

    async function loadCalendar(options = {}) {
        const year = state.calendarMonth.getFullYear();
        const month = state.calendarMonth.getMonth() + 1;
        const loadKey = `${year}-${month}`;
        if (state.calendarLoadPromise && state.calendarLoadKey === loadKey) {
            return state.calendarLoadPromise;
        }

        const requestId = ++state.calendarRequestId;
        if (!el("autotag-history-calendar")?.children.length) {
            renderCalendar([]);
        }

        state.calendarLoadKey = loadKey;
        state.calendarLoadPromise = (async () => {
            const payload = await fetchJson(`/api/autotag/history/calendar?year=${year}&month=${month}`);
            if (requestId !== state.calendarRequestId) {
                return;
            }
            const days = payload?.days || [];
            renderCalendar(days);

            const availableDates = days
                .map((day) => day.date)
                .filter(Boolean)
                .sort()
                .reverse();
            const selectedDateInViewedMonth = state.selectedDate
                && state.selectedDate.startsWith(`${year}-${String(month).padStart(2, "0")}`);
            const selectedStillVisible = selectedDateInViewedMonth
                && (availableDates.includes(state.selectedDate) || options.preserveSelection === true);
            if (selectedStillVisible) {
                await loadRunsForDate(state.selectedDate, {
                    preserveSelection: options.preserveSelection === true
                });
                return;
            }

            const today = new Date();
            const todayToken = toDateToken(today);
            const viewedMonthIsCurrent = today.getFullYear() === year && today.getMonth() + 1 === month;
            let defaultDate = availableDates[0];
            if (availableDates.includes(todayToken)) {
                defaultDate = todayToken;
            } else if (!defaultDate) {
                defaultDate = viewedMonthIsCurrent
                    ? todayToken
                    : `${year}-${String(month).padStart(2, "0")}-01`;
            }
            await loadRunsForDate(defaultDate);
        })();

        try {
            await state.calendarLoadPromise;
        } catch (error) {
            if (requestId !== state.calendarRequestId) {
                return;
            }
            console.warn("Failed to load AutoTag calendar", error);
            const container = el("autotag-history-calendar");
            if (container) {
                container.innerHTML = '<div class="autotag-run-empty">Failed to load AutoTag calendar.</div>';
            }
            if (!Array.isArray(state.historyStatus) || state.historyStatus.length === 0) {
                state.runSelectionMessage = "Failed to load the full AutoTag log.";
                renderFilteredHistory();
            }
        } finally {
            if (state.calendarLoadKey === loadKey) {
                state.calendarLoadKey = "";
                state.calendarLoadPromise = null;
            }
        }
    }

    function hasLiveDetailPayload(job) {
        return Array.isArray(job?.statusHistory)
            || Array.isArray(job?.logs)
            || typeof job?.logs === "string";
    }

    function getLiveDetailRefreshIntervalMs(status) {
        return String(status || "").toLowerCase() === STATUS_RUNNING
            ? runningDetailRefreshMs
            : idleDetailRefreshMs;
    }

    async function refreshHistoryIfSelectedLiveRun(force = false) {
        if (!state.selectedRunId || state.selectedRunId !== state.liveJobId || !hasActiveLiveRun()) {
            return;
        }

        const now = Date.now();
        const refreshIntervalMs = getLiveDetailRefreshIntervalMs(state.liveJobSummary?.status);
        if (!force && (now - state.lastHistoryDetailsFetchedAt) < refreshIntervalMs) {
            return;
        }

        await loadRunDetails(state.selectedRunId);
    }

    function shouldHydrateLiveRunDetails(job) {
        if (!job?.id || !hasActiveLiveRun()) {
            return false;
        }

        if (document.hidden) {
            return false;
        }

        if (isAutoTagStatusTabActive()) {
            return true;
        }

        if (shouldFollowLiveRunInHistory()) {
            return true;
        }

        return normalizeRunId(state.selectedRunId) === normalizeRunId(job.id);
    }

    async function tryHydrateLiveRunDetails(job) {
        if (!shouldHydrateLiveRunDetails(job)) {
            return;
        }

        const refreshIntervalMs = getLiveDetailRefreshIntervalMs(job?.status);
        if ((Date.now() - state.lastLiveDetailsFetchedAt) < refreshIntervalMs) {
            return;
        }

        try {
            const detailed = await fetchJson(`/api/autotag/jobs/${encodeURIComponent(job.id)}?includeLogs=true&includeStatusHistory=true`);
            state.lastLiveDetailsFetchedAt = Date.now();
            await applyPolledJob(detailed, normalizeLogLines(detailed.logs));
        } catch (error) {
            console.warn("Failed to hydrate detailed live AutoTag payload", error);
        }
    }

    async function pollJob() {
        try {
            const cachedJobId = localStorage.getItem(JOB_KEY) || "";
            const latestJob = await tryFetchLatestJob();
            if (latestJob?.id) {
                syncPolledJobId(cachedJobId, latestJob.id);
                await applyPolledJob(latestJob, normalizeLogLines(latestJob.logs));
                await tryHydrateLiveRunDetails(latestJob);
                schedulePoll();
                return;
            }

            if (!cachedJobId) {
                resetLivePollingState();
                schedulePoll();
                return;
            }

            try {
                const job = await fetchJson(`/api/autotag/jobs/${encodeURIComponent(cachedJobId)}?includeLogs=false&includeStatusHistory=false`);
                const hydratedJob = { ...job, id: job?.id || cachedJobId };
                await applyPolledJob(hydratedJob, normalizeLogLines(job.logs));
                await tryHydrateLiveRunDetails(hydratedJob);
            } catch (error) {
                console.warn("Failed to refresh live AutoTag status.", error);
                if (error?.status === 404) {
                    localStorage.removeItem(JOB_KEY);
                    resetLivePollingState();
                } else {
                    updateStatus(cachedJobId, STATUS_ERROR);
                    updateProgressBar({ status: STATUS_FAILED });
                }
            }

            schedulePoll();
        } catch (error) {
            console.warn("AutoTag polling loop failed; retrying.", error);
            schedulePoll();
        }
    }

    async function tryFetchLatestJob() {
        try {
            return await fetchJson("/api/autotag/jobs/latest?includeLogs=false&includeStatusHistory=false");
        } catch {
            // ignore and fall back to cached job
            return null;
        }
    }

    function syncPolledJobId(currentJobId, nextJobId) {
        if (!nextJobId || currentJobId === nextJobId) {
            return currentJobId;
        }

        localStorage.setItem(JOB_KEY, nextJobId);
        return nextJobId;
    }

    function resetLivePollingState() {
        state.liveJobId = null;
        state.liveJobSummary = null;
        state.lastLiveDetailsFetchedAt = 0;
        updateStatus("Idle", "waiting");
        updateLogs([]);
        updateLiveMetadata(null);
        updateProgressBar(null);
    }

    async function applyPolledJob(job, logs) {
        state.liveJobId = job?.id || null;
        state.liveJobSummary = buildSummaryFromLiveJob(job);
        if (shouldResetManualHistorySelectionForLiveRun(job)) {
            state.manualHistorySelection = false;
        }
        updateStatus(job.id, job.status);
        offerResumeIfResumable(job);
        const hasLogsPayload = Array.isArray(job?.logs) || typeof job?.logs === "string";
        if (hasLogsPayload) {
            updateLogs(logs);
        }
        updateLiveMetadata(hasLogsPayload ? { ...job, logs } : job);
        updateProgressBar(job);
        const hasDetails = hasLiveDetailPayload(job);
        if (hasActiveLiveRun()) {
            state.terminalHistorySyncedRunId = null;
        }
        if (shouldFollowLiveRunInHistory()) {
            state.selectedRunId = job.id;
            state.selectedDate = getLiveRunDateToken(job);
            renderRunList(state.archivedRuns);
            await refreshHistoryIfSelectedLiveRun();
        }
        if (job.status === STATUS_RUNNING && !shouldFollowLiveRunInHistory() && hasDetails) {
            await refreshHistoryIfSelectedLiveRun();
        }
        const selectedRunCompleted = isHistoryTabActive()
            && isTerminalRunStatus(job.status)
            && normalizeRunId(state.selectedRunId) === normalizeRunId(job.id)
            && state.terminalHistorySyncedRunId !== normalizeRunId(job.id);
        if (selectedRunCompleted && await loadRunDetails(job.id)) {
            state.terminalHistorySyncedRunId = normalizeRunId(job.id);
        }

        globalThis.dispatchEvent(new CustomEvent("deezspotag:activities-live-update", {
            detail: {
                source: "autotag",
                status: job?.status || "",
                runId: job?.id || ""
            }
        }));
    }

    // Surface the shared resume banner when the polled run ended in a resumable
    // state (paused / interrupted / failed with a checkpoint). The module is
    // chain-loaded with this script by the Activities page.
    function offerResumeIfResumable(job) {
        if (!job || !window.EnhancementResume || typeof window.EnhancementResume.offerResume !== "function") {
            return;
        }
        if (!isTerminalRunStatus(job.status)) {
            return;
        }
        window.EnhancementResume.offerResume(job.id, job);
    }

    function schedulePoll() {
        if (pollTimer) {
            clearTimeout(pollTimer);
        }
        pollTimer = setTimeout(pollJob, pollIntervalMs);
    }

    async function refreshNow(options = {}) {
        if (!hasStatusUI()) {
            return;
        }

        if (pollTimer) {
            clearTimeout(pollTimer);
            pollTimer = null;
        }

        if (options.resetLiveFollow === true) {
            state.manualHistorySelection = false;
        }

        if (options.loadCalendar === true) {
            await loadCalendar();
        }

        await pollJob();
    }

    function scheduleAutoTagRunRefresh(payload) {
        if (document.hidden || !isHistoryTabActive()) {
            return;
        }

        if (realtimeRefreshTimer) {
            clearTimeout(realtimeRefreshTimer);
        }
        realtimeRefreshTimer = setTimeout(() => {
            realtimeRefreshTimer = null;
            void refreshAutoTagRunHistory(payload);
        }, realtimeRefreshDelayMs);
    }

    async function refreshAutoTagRunHistory(payload) {
        const date = payload?.date || state.selectedDate || toDateToken(new Date());
        const runDate = date instanceof Date ? toDateToken(date) : String(date || "");
        const runId = normalizeRunId(payload?.runId);
        const runMonth = runDate.length >= 7 ? runDate.slice(0, 7) : "";
        const selectedMonth = `${state.calendarMonth.getFullYear()}-${String(state.calendarMonth.getMonth() + 1).padStart(2, "0")}`;
        if (runMonth && runMonth !== selectedMonth) {
            return;
        }

        await loadCalendar({ preserveSelection: true });
        await refreshRealtimeRunDetails(runId, runDate);
    }

    async function refreshRealtimeRunDetails(runId, runDate) {
        if (!runId) {
            return;
        }

        const selectedRunId = normalizeRunId(state.selectedRunId);
        const shouldRefreshSelectedRun = selectedRunId === runId;
        const shouldFollowRun = !state.manualHistorySelection && runDate && runDate === state.selectedDate;
        if (!shouldRefreshSelectedRun && !shouldFollowRun) {
            return;
        }

        try {
            await loadRunDetails(runId);
        } catch (error) {
            console.warn("Failed to refresh AutoTag run details after realtime update", error);
        }
    }

    function connectRealtimeHistory() {
        if (signalRConnection || !globalThis.signalR) {
            return;
        }

        signalRConnection = new globalThis.signalR.HubConnectionBuilder()
            .withUrl(signalRHubUrl)
            .withAutomaticReconnect()
            .build();
        signalRConnection.on("autotagRunChanged", scheduleAutoTagRunRefresh);
        signalRConnection.start().catch((error) => {
            console.warn("AutoTag history realtime connection failed", error);
            signalRConnection = null;
        });
    }

    function bindPageResumeRefresh() {
        globalThis.addEventListener("focus", () => {
            if (!document.hidden) {
                void refreshNow({ loadCalendar: isHistoryTabActive() });
            }
        });

        globalThis.addEventListener("pageshow", () => {
            if (!document.hidden) {
                void refreshNow({ loadCalendar: isHistoryTabActive() });
            }
        });

        document.addEventListener("visibilitychange", () => {
            if (!document.hidden) {
                void refreshNow({ loadCalendar: isHistoryTabActive() });
            }
        });
    }

    function bindDateRolloverRefresh() {
        if (dateRolloverTimer) {
            clearInterval(dateRolloverTimer);
        }

        dateRolloverTimer = setInterval(() => {
            const todayToken = toDateToken(new Date());
            if (todayToken === state.currentTodayToken) {
                return;
            }

            const previousTodayToken = state.currentTodayToken;
            state.currentTodayToken = todayToken;
            if (!isHistoryTabActive()) {
                return;
            }

            const shouldMoveToToday = !state.manualHistorySelection || state.selectedDate === previousTodayToken;
            if (shouldMoveToToday) {
                state.manualHistorySelection = false;
                const today = new Date();
                state.calendarMonth = new Date(today.getFullYear(), today.getMonth(), 1);
                state.selectedDate = todayToken;
            }

            void loadCalendar();
        }, 60000);

        globalThis.addEventListener("beforeunload", () => {
            if (dateRolloverTimer) {
                clearInterval(dateRolloverTimer);
                dateRolloverTimer = null;
            }
        });
    }

    function bindFilterButtons() {
        document.querySelectorAll(".autotag-filter-toolbar button[data-filter]").forEach((btn) => {
            btn.addEventListener("click", () => setFilter(btn.dataset.filter || "all"));
        });
        document.querySelectorAll(".autotag-view-toggle button[data-view]").forEach((btn) => {
            btn.addEventListener("click", () => {
                state.manualHistoryViewSelection = true;
                state.autoSwitchedHistoryView = null;
                setHistoryView(btn.dataset.view || "tags");
            });
        });
        setHistoryView(state.historyView);
    }

    function bindDiffActions() {
        const tableBody = el("autotag-status-table");
        if (!tableBody) {
            return;
        }

        tableBody.addEventListener("click", (event) => {
            const button = event.target.closest(".autotag-diff-btn");
            if (!button) {
                return;
            }

            const encodedPath = button.dataset.path || "";
            const encodedPlatform = button.dataset.platform || "";
            if (!encodedPath || !encodedPlatform) {
                return;
            }

            showTagDiff(decodeURIComponent(encodedPath), decodeURIComponent(encodedPlatform));
        });
    }

    function bindHistoryNavigation() {
        el("autotag-history-prev-month")?.addEventListener("click", async () => {
            state.calendarMonth = new Date(state.calendarMonth.getFullYear(), state.calendarMonth.getMonth() - 1, 1);
            state.manualHistorySelection = true;
            await loadCalendar();
        });

        el("autotag-history-next-month")?.addEventListener("click", async () => {
            state.calendarMonth = new Date(state.calendarMonth.getFullYear(), state.calendarMonth.getMonth() + 1, 1);
            state.manualHistorySelection = true;
            await loadCalendar();
        });

        el("autotag-history-calendar")?.addEventListener("click", async (event) => {
            const button = event.target.closest(".autotag-calendar-day[data-date]");
            if (!button) {
                return;
            }

            await loadRunsForDate(button.dataset.date, { manual: true });
        });

        el("autotag-history-run-list")?.addEventListener("click", async (event) => {
            const actionButton = event.target.closest("[data-run-action]");
            if (actionButton) {
                event.preventDefault();
                event.stopPropagation();
                const jobId = actionButton.dataset.runId;
                const action = actionButton.dataset.runAction;
                if (!jobId || (action !== "resume" && action !== "cancel")) {
                    return;
                }

                actionButton.disabled = true;
                const outcome = action === "resume"
                    ? await window.EnhancementResume?.resumeJob(jobId)
                    : await window.EnhancementResume?.cancelJob(jobId);
                actionButton.disabled = false;
                if (outcome?.ok) {
                    // Re-render the list so the entry reflects resumed/canceled state.
                    await loadRunsForDate(state.selectedDate, { preserveSelection: true });
                }
                return;
            }

            const button = event.target.closest(".autotag-run-item[data-run-id]");
            if (!button) {
                return;
            }

            state.manualHistorySelection = true;
            await loadRunDetails(button.dataset.runId);
        });

        el("autotag-history-run-list")?.addEventListener("keydown", async (event) => {
            if (event.key !== "Enter" && event.key !== " ") {
                return;
            }
            const button = event.target.closest(".autotag-run-item[data-run-id]");
            if (!button || event.target.closest("[data-run-action]")) {
                return;
            }
            event.preventDefault();
            state.manualHistorySelection = true;
            await loadRunDetails(button.dataset.runId);
        });
    }

    function normalizeCompareValue(value) {
        if (Array.isArray(value)) {
            return value.map((item) => String(item || "").trim()).filter(Boolean).join("|").toLowerCase();
        }
        if (value === null || value === undefined || value === "") {
            return "";
        }
        if (typeof value === "boolean") {
            return value ? "true" : "false";
        }
        return String(value).trim().toLowerCase();
    }

    function formatValue(value) {
        if (Array.isArray(value)) {
            const items = value.map((item) => String(item || "").trim()).filter(Boolean);
            return items.length ? items.join(", ") : "--";
        }
        if (value === null || value === undefined || value === "") {
            return "--";
        }
        if (typeof value === "boolean") {
            return value ? "Yes" : "No";
        }
        return String(value);
    }

    function normalizeTagMap(tags) {
        const map = new Map();
        if (!tags) {
            return map;
        }
        Object.entries(tags).forEach(([key, values]) => {
            map.set(String(key).toLowerCase(), {
                label: key,
                values: Array.isArray(values) ? values : []
            });
        });
        return map;
    }

    function formatRetainedSource(value) {
        if (!value) {
            return "--";
        }
        if (String(value).toLowerCase() === "original") {
            return "Original file";
        }
        return value;
    }

    function enableDiffColumnResizing(table) {
        if (!table) {
            return;
        }

        const headerCells = Array.from(table.querySelectorAll("thead th"));
        const cols = Array.from(table.querySelectorAll("colgroup col"));
        if (headerCells.length < 2 || cols.length !== headerCells.length) {
            return;
        }

        queueDiffTableResizeInitialization(table, headerCells, cols);
    }

    function queueDiffTableResizeInitialization(table, headerCells, cols) {
        let attempts = 0;
        const maxAttempts = 20;
        const waitForLayout = () => {
            attempts += 1;
            if (initializeDiffTableResizing(table, headerCells, cols)) {
                return;
            }
            if (attempts < maxAttempts) {
                globalThis.requestAnimationFrame(waitForLayout);
            }
        };
        globalThis.requestAnimationFrame(waitForLayout);
    }

    function initializeDiffTableResizing(table, headerCells, cols) {
        const tableRect = table.getBoundingClientRect();
        if (tableRect.width <= 0) {
            return false;
        }

        const measured = headerCells.map((cell) => Math.max(80, Math.round(cell.getBoundingClientRect().width)));
        const totalWidth = measured.reduce((sum, value) => sum + value, 0);
        cols.forEach((col, index) => {
            col.style.width = `${measured[index]}px`;
        });
        table.style.width = `${Math.max(640, totalWidth)}px`;
        table.style.tableLayout = "fixed";

        const minWidths = measured.map((value, index) => {
            if (index === 0) {
                return 140;
            }
            if (index === measured.length - 1) {
                return 100;
            }
            return 90;
        });

        headerCells.forEach((header, index) => {
            bindDiffHeaderResizeHandle(header, index, headerCells, cols, minWidths);
        });

        return true;
    }

    function bindDiffHeaderResizeHandle(header, index, headerCells, cols, minWidths) {
        if (index >= headerCells.length - 1 || header.dataset.colResizableBound === "1") {
            return;
        }

        header.dataset.colResizableBound = "1";
        header.classList.add("autotag-col-resizable");

        const handle = createDiffResizeHandle();
        header.appendChild(handle);

        const startResize = (event) => beginDiffColumnResize(event, index, header, headerCells, cols, minWidths);
        header.addEventListener("pointerdown", (event) => {
            if (!isDiffHeaderEdgePointerDown(event, header)) {
                return;
            }
            startResize(event);
        });
        handle.addEventListener("pointerdown", startResize);
    }

    function createDiffResizeHandle() {
        const handle = document.createElement("button");
        handle.type = "button";
        handle.className = "autotag-col-resize-handle";
        handle.setAttribute("aria-hidden", "true");
        handle.setAttribute("tabindex", "-1");
        return handle;
    }

    function isDiffHeaderEdgePointerDown(event, header) {
        if (event.button !== 0) {
            return false;
        }
        const rect = header.getBoundingClientRect();
        const edgeHotZone = 18;
        return (rect.right - event.clientX) <= edgeHotZone;
    }

    function beginDiffColumnResize(event, index, header, headerCells, cols, minWidths) {
        if (event.button !== 0) {
            return;
        }

        event.preventDefault();
        const currentWidths = cols.map((col, colIndex) => {
            const explicit = Number.parseFloat(col.style.width);
            return Number.isFinite(explicit) && explicit > 0
                ? explicit
                : Math.max(80, headerCells[colIndex]?.getBoundingClientRect().width || 80);
        });
        const startX = event.clientX;
        const leftStart = currentWidths[index];
        const rightStart = currentWidths[index + 1];
        const leftMin = minWidths[index];
        const rightMin = minWidths[index + 1];
        document.body.classList.add("autotag-col-resizing");

        const resizeState = {
            startX,
            leftStart,
            rightStart,
            leftMin,
            rightMin,
            cols,
            index
        };
        const onPointerMove = (moveEvent) => applyDiffColumnResize(moveEvent, resizeState);
        const onPointerUp = () => endDiffColumnResize(onPointerMove, onPointerUp);
        globalThis.addEventListener("pointermove", onPointerMove);
        globalThis.addEventListener("pointerup", onPointerUp);
        globalThis.addEventListener("pointercancel", onPointerUp);
    }

    function applyDiffColumnResize(moveEvent, resizeState) {
        const { startX, leftStart, rightStart, leftMin, rightMin, cols, index } = resizeState;
        const delta = moveEvent.clientX - startX;
        let leftWidth = leftStart + delta;
        let rightWidth = rightStart - delta;

        if (leftWidth < leftMin) {
            const deficit = leftMin - leftWidth;
            leftWidth += deficit;
            rightWidth -= deficit;
        }
        if (rightWidth < rightMin) {
            const deficit = rightMin - rightWidth;
            rightWidth += deficit;
            leftWidth -= deficit;
        }

        leftWidth = Math.max(leftMin, leftWidth);
        rightWidth = Math.max(rightMin, rightWidth);

        cols[index].style.width = `${Math.round(leftWidth)}px`;
        cols[index + 1].style.width = `${Math.round(rightWidth)}px`;
    }

    function endDiffColumnResize(onPointerMove, onPointerUp) {
        document.body.classList.remove("autotag-col-resizing");
        globalThis.removeEventListener("pointermove", onPointerMove);
        globalThis.removeEventListener("pointerup", onPointerUp);
        globalThis.removeEventListener("pointercancel", onPointerUp);
    }

    function buildDiffRows(before, after, diff) {
        const rows = [];
        const beforeMeta = before?.meta || {};
        const afterMeta = after?.meta || {};
        const retainedSources = diff?.retainedSources || {};
        const metaFields = [
            { key: "title", label: "Title" },
            { key: "artists", label: "Artists" },
            { key: "album", label: "Album" },
            { key: "albumArtists", label: "Album Artists" },
            { key: "composers", label: "Composers" },
            { key: "trackNumber", label: "Track #" },
            { key: "trackTotal", label: "Track Total" },
            { key: "releaseType", label: "Release Type" },
            { key: "discNumber", label: "Disc #" },
            { key: "discTotal", label: "Disc Total" },
            { key: "genres", label: "Genres" },
            { key: "bpm", label: "BPM" },
            { key: "rating", label: "Rating" },
            { key: "year", label: "Year" },
            { key: "key", label: "Key" },
            { key: "isrc", label: "ISRC" },
            { key: "hasArtwork", label: "Has Artwork" },
            { key: "artworkDescription", label: "Artwork Description" },
            { key: "artworkType", label: "Artwork Type" }
        ];

        metaFields.forEach((field) => {
            const beforeVal = beforeMeta[field.key];
            const afterVal = afterMeta[field.key];
            if (normalizeCompareValue(beforeVal) !== normalizeCompareValue(afterVal)) {
                rows.push({
                    label: field.label,
                    before: formatValue(beforeVal),
                    after: formatValue(afterVal),
                    retainedSource: retainedSources[field.key] || null
                });
            }
        });

        const beforeTags = normalizeTagMap(before?.tags);
        const afterTags = normalizeTagMap(after?.tags);
        const tagKeys = new Set([...beforeTags.keys(), ...afterTags.keys()]);
        tagKeys.forEach((key) => {
            const beforeEntry = beforeTags.get(key);
            const afterEntry = afterTags.get(key);
            const beforeVal = beforeEntry?.values ?? [];
            const afterVal = afterEntry?.values ?? [];
            if (normalizeCompareValue(beforeVal) !== normalizeCompareValue(afterVal)) {
                rows.push({
                    label: `Tag: ${afterEntry?.label || beforeEntry?.label || key}`,
                    before: formatValue(beforeVal),
                    after: formatValue(afterVal),
                    retainedSource: retainedSources[`tag:${String(key).toLowerCase()}`] || null
                });
            }
        });

        return rows;
    }

    function getServerDiffRows(diff) {
        if (Array.isArray(diff?.rows)) {
            return diff.rows;
        }
        return buildDiffRows(diff?.before, diff?.after, diff);
    }

    function formatDiffCell(value, detail) {
        const text = value ?? "--";
        return detail ? `${text} (${detail})` : text;
    }

    function appendDiffSection(container, heading, rows, emptyText) {
        if (heading) {
            const headingEl = document.createElement("div");
            headingEl.className = "autotag-diff-section-title";
            headingEl.textContent = heading;
            container.appendChild(headingEl);
        }

        if (!rows.length) {
            const empty = document.createElement("div");
            empty.className = "autotag-diff-empty";
            empty.textContent = emptyText;
            container.appendChild(empty);
            return;
        }

        const showRetainedColumn = rows.some((row) => !!row.retainedSource);
        const table = document.createElement("table");
        table.className = "autotag-diff-table";
        const colgroup = document.createElement("colgroup");
        const colCount = showRetainedColumn ? 4 : 3;
        for (let index = 0; index < colCount; index += 1) {
            colgroup.appendChild(document.createElement("col"));
        }
        table.appendChild(colgroup);
        const thead = document.createElement("thead");
        thead.innerHTML = showRetainedColumn
            ? "<tr><th>Field</th><th>Before</th><th>After</th><th>Retained Source</th></tr>"
            : "<tr><th>Field</th><th>Before</th><th>After</th></tr>";
        table.appendChild(thead);
        const tbody = document.createElement("tbody");
        rows.forEach((row) => {
            const tr = document.createElement("tr");
            const tdLabel = document.createElement("td");
            const tdBefore = document.createElement("td");
            const tdAfter = document.createElement("td");
            tdLabel.textContent = row.label;
            tdBefore.textContent = formatDiffCell(row.before, row.beforeDetail);
            tdAfter.textContent = formatDiffCell(row.after, row.afterDetail);
            tr.appendChild(tdLabel);
            tr.appendChild(tdBefore);
            tr.appendChild(tdAfter);
            if (showRetainedColumn) {
                const tdRetained = document.createElement("td");
                tdRetained.textContent = formatRetainedSource(row.retainedSource);
                tr.appendChild(tdRetained);
            }
            tbody.appendChild(tr);
        });
        table.appendChild(tbody);
        const tableWrap = document.createElement("div");
        tableWrap.className = "autotag-diff-table-wrap";
        tableWrap.appendChild(table);
        container.appendChild(tableWrap);
        enableDiffColumnResizing(table);
    }

    function buildDiffContent(diff) {
        const container = document.createElement("div");
        container.className = "autotag-diff-panel";

        if (diff?.path) {
            const pathEl = document.createElement("div");
            pathEl.className = "autotag-diff-path";
            pathEl.textContent = diff.path;
            container.appendChild(pathEl);
        }

        if (diff?.targetPlatform) {
            const summaryEl = document.createElement("div");
            summaryEl.className = "autotag-diff-empty";
            summaryEl.textContent = diff?.isFinalPlatformDiff
                ? `Final cumulative comparison: ${diff?.basePlatform || "original"} -> ${diff.targetPlatform}.`
                : `Cumulative comparison: ${diff?.basePlatform || "original"} -> ${diff.targetPlatform}.`;
            container.appendChild(summaryEl);
        }

        const notes = [];
        const hasBefore = !!diff?.before;
        const hasAfter = !!diff?.after;
        if (!hasBefore) {
            notes.push("Before snapshot not captured.");
        }
        if (!hasAfter) {
            notes.push("After snapshot not captured.");
        }
        if (notes.length) {
            const noteEl = document.createElement("div");
            noteEl.className = "autotag-diff-empty";
            noteEl.textContent = notes.join(" ");
            container.appendChild(noteEl);
        }

        if (!hasBefore || !hasAfter) {
            // A comparison needs both snapshots; a lone snapshot is never
            // rendered as additions or removals.
            appendDiffSection(
                container,
                null,
                [],
                "Comparison unavailable: both before and after snapshots are required.");
        } else {
            appendDiffSection(
                container,
                null,
                getServerDiffRows(diff),
                "No tag changes captured for this track.");
        }

        if (diff?.stagePlatform || diff?.stageAvailable) {
            const stageRows = Array.isArray(diff.stageRows) ? diff.stageRows : [];
            appendDiffSection(
                container,
                `This step: ${diff.stagePlatform || diff.targetPlatform || "previous"}`,
                diff.stageAvailable ? stageRows : [],
                diff.stageAvailable ? "No changes in this step." : "This step snapshot unavailable.");
        }

        return container;
    }

    async function showTagDiff(path, platform) {
        const jobId = state.selectedRunId || state.liveJobId || localStorage.getItem(JOB_KEY);
        if (!jobId) {
            showToast("No AutoTag job available for diff.", "warning");
            return;
        }

        let diff = null;
        let diffErrorMessage = "";
        try {
            const query = new URLSearchParams({ path });
            if (platform) {
                query.set("platform", platform);
            }
            const response = await fetch(`/api/autotag/jobs/${encodeURIComponent(jobId)}/tag-diff?${query.toString()}`);
            if (response.ok) {
                diff = await response.json();
            } else {
                const payload = await tryReadTagDiffPayload(response);
                diffErrorMessage = buildTagDiffErrorMessage(response.status, payload);
            }
        } catch (error) {
            console.warn("Failed to load AutoTag diff", error);
            diffErrorMessage = "Failed to load tag diff due to a network or server error.";
        }

        if (!diff) {
            if (globalThis.DeezSpoTag?.ui?.showModal) {
                await globalThis.DeezSpoTag.ui.showModal({
                    title: "Tag diff unavailable",
                    message: diffErrorMessage || "No before/after snapshot is available for this track.",
                    buttons: [{ label: "Close", value: true, primary: true }]
                });
            } else {
                showToast(diffErrorMessage || "No tag diff available for this track.", "warning");
            }
            return;
        }

        const content = buildDiffContent(diff);
        if (globalThis.DeezSpoTag?.ui?.showModal) {
            await globalThis.DeezSpoTag.ui.showModal({
                title: `Tag diff: ${toFileName(path)}`,
                message: "",
                dialogClass: "is-resizable",
                contentElement: content,
                buttons: [{ label: "Close", value: true, primary: true }]
            });
        }
    }

    async function tryReadTagDiffPayload(response) {
        try {
            return await response.json();
        } catch {
            return null;
        }
    }

    function buildTagDiffErrorMessage(statusCode, payload) {
        if (statusCode === 404) {
            return payload?.message
                || "No before/after tag snapshot was captured for this track in the selected run.";
        }
        if (statusCode === 400) {
            return payload?.message
                || payload?.error
                || "Track path is outside configured AutoTag roots.";
        }
        if (statusCode === 401 || statusCode === 403) {
            return "You are not authorized to load tag diff data.";
        }

        return payload?.message
            || payload?.error
            || `Failed to load tag diff (HTTP ${statusCode}).`;
    }

    async function initializeAutoTagStatus() {
        if (!hasStatusUI()) {
            return;
        }

        globalThis.DeezSpoTagAutoTagStatus = {
            refresh: (options) => refreshNow(options)
        };

        bindFilterButtons();
        bindDiffActions();
        bindHistoryNavigation();
        bindPageResumeRefresh();
        bindDateRolloverRefresh();
        connectRealtimeHistory();
        void pollJob();
        if (isHistoryTabActive()) {
            void loadCalendar();
        }
    }

    if (document.readyState === "loading") {
        document.addEventListener("DOMContentLoaded", initializeAutoTagStatus);
    } else {
        void initializeAutoTagStatus();
    }
})();
