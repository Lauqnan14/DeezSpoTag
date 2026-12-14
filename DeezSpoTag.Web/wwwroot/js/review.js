(function () {
    "use strict";

    var LABELS = { title: "Title", artist: "Artist", album: "Album", isrc: "ISRC", duration: "Duration" };
    var ORDER = ["title", "artist", "album", "isrc", "duration"];
    var CLOCK = '<svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="#00bfff" stroke-width="2.2" aria-label="Duration"><circle cx="12" cy="12" r="9"/><path d="M12 7v5l3 2"/></svg>';

    var host = document.getElementById("review-items");

    function esc(s) {
        return String(s == null ? "" : s).replace(/[&<>"']/g, function (m) {
            return { "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[m];
        });
    }

    function fmtDuration(seconds) {
        if (seconds == null || !Number.isFinite(Number(seconds))) return "";
        var s = Math.max(0, Math.round(Number(seconds)));
        var m = Math.floor(s / 60);
        return m + ":" + (s % 60 < 10 ? "0" : "") + (s % 60);
    }

    function fieldValue(source, key) {
        if (!source) return "";
        if (key === "duration") return fmtDuration(source.durationSeconds);
        var value = source[key];
        return value == null ? "" : String(value);
    }

    function doFetch(resource, options) {
        if (typeof window.activityFetch === "function") {
            return window.activityFetch(resource, options);
        }
        var opts = options ? Object.assign({}, options) : {};
        opts.credentials = opts.credentials || "same-origin";
        return fetch(resource, opts);
    }

    function readError(response) {
        return response.clone().json()
            .then(function (payload) { return payload && payload.error ? payload.error : null; })
            .catch(function () { return null; })
            .then(function (message) {
                if (message) return message;
                return response.clone().text()
                    .then(function (text) { return text && text.trim() ? text.trim().slice(0, 300) : null; })
                    .catch(function () { return null; });
            })
            .then(function (message) {
                return message || ("Request failed (" + response.status + ").");
            });
    }

    function initialsFor(title) {
        var words = String(title || "?").trim().split(/\s+/).filter(Boolean);
        var text = words.length >= 2 ? words[0][0] + words[1][0] : (words[0] || "?").slice(0, 2);
        return esc(text.toUpperCase());
    }

    function coverHtml(item, values) {
        return '<span class="qt-track-art">' + initialsFor(values.title) +
            '<img alt="" loading="lazy" src="/api/review/items/' + encodeURIComponent(item.id) + '/thumb?size=88" onerror="this.remove()">' +
            '</span>';
    }

    // Artist/Album/ISRC stack as labelled full-width fields on narrow screens.
    function isStackedField(key) {
        return key === "artist" || key === "album" || key === "isrc";
    }

    function plainCell(key, value) {
        var cls = key === "duration" ? "cell cell-duration" : "cell" + (isStackedField(key) ? " cell-field" : "");
        return '<div class="' + cls + '" data-label="' + esc(LABELS[key]) + '"><span class="v">' + esc(value) + '</span></div>';
    }

    function hasQueuedPreview(item) {
        var preview = item.queuedPreview || {};
        return !!(preview.deezerTrackId || preview.previewUrl);
    }

    // Tracklist playback anatomy: the track-number cell swaps its number for the
    // Material play_arrow icon on hover (and keeps it, as pause, while playing).
    // The queued row previews the originally requested tracklist track; the editor
    // row plays the downloaded (flagged) file. Independent sources, like real rows.
    function numberCellHtml(item, kind) {
        var disabled = kind === "queued" ? !hasQueuedPreview(item) : !!item.fileMissing;
        var title = disabled
            ? (kind === "queued" ? "No queued preview available" : "Flagged file is missing")
            : (kind === "queued" ? "Play queued preview" : "Play flagged file");
        return '<div class="cell cell-num track-number">' +
            '<span class="track-num">1</span>' +
            '<span class="material-icons preview-controls' + (disabled ? " is-disabled" : "") + '" data-preview-kind="' + kind + '" role="button" tabindex="0" title="' + esc(title) + '" aria-label="' + esc(title) + '">play_arrow</span>' +
            '</div>';
    }

    // Artwork is its own field/cell, separate from the title — as in the tracklist,
    // where the album art element spins on its own while its row is playing.
    function artCellHtml(item, values) {
        return '<div class="cell cell-art">' + coverHtml(item, values) + '</div>';
    }

    function queuedRow(item) {
        var q = item.queued || {};
        return numberCellHtml(item, "queued") + artCellHtml(item, q) +
            '<div class="cell cell-title">' +
            '<span class="qt-track-title">' + esc(fieldValue(q, "title")) + '</span></div>' +
            plainCell("artist", fieldValue(q, "artist")) +
            plainCell("album", fieldValue(q, "album")) +
            plainCell("isrc", fieldValue(q, "isrc")) +
            plainCell("duration", fieldValue(q, "duration"));
    }

    function candidateLabel(item) {
        if (item.candidateSource === "shazam") return "Shazam";
        if (item.candidateSource === "finalized_file") return "Flagged file";
        return "Candidate";
    }

    function ddMenuHtml(item, key, currentValue) {
        var candidate = item.candidate || {};
        var alt = fieldValue(candidate, key);
        var right = key === "duration" ? " dd-right" : "";
        var label = candidateLabel(item);
        var head = key === "duration" ? label + " duration" : label + " alternative";
        var items;
        if (key === "duration") {
            items = '<span class="dd-static"><span class="dd-src">In file</span>' + esc(currentValue) + '</span>' +
                '<span class="dd-static"><span class="dd-src">' + esc(label) + '</span>' + esc(alt) + ' <span class="dd-note">(read-only)</span></span>';
        } else {
            items = '<button type="button" class="dd-item" data-keep="1"><span class="dd-src">In file</span>' + esc(currentValue) + '</button>' +
                '<button type="button" class="dd-item" data-use="' + esc(alt) + '"><span class="dd-src">' + esc(label) + '</span>' + esc(alt) + '</button>';
        }
        return '<span class="dd-menu' + right + '" hidden><span class="dd-head">' + head + '</span>' + items + '</span>';
    }

    function editorCell(item, key, values) {
        var flagged = Array.isArray(item.flaggedFields) && item.flaggedFields.indexOf(key) >= 0;
        var value = fieldValue(values, key);
        // Highlights are automatic (server-derived), but a dropdown with no
        // candidate value to offer would be an empty menu — only show it when
        // a candidate value actually exists for this field.
        var candidateValue = fieldValue(item.candidate || {}, key);
        var hasCandidate = flagged && String(candidateValue == null ? "" : candidateValue).trim() !== "";
        var alternativeLabel = candidateLabel(item) + " alternative for " + LABELS[key];
        if (key === "duration") {
            return '<div class="cell cell-duration' + (flagged ? " is-flagged" : "") + '" data-label="' + esc(LABELS[key]) + '">' +
                '<span class="cell-main" style="justify-content:flex-end"><span class="v" data-duration-value>' + esc(value) + '</span>' +
                (hasCandidate ? '<button type="button" class="dd-btn" data-dd aria-haspopup="true" aria-expanded="false" aria-label="' + esc(alternativeLabel) + '">\u25be</button>' : '') +
                '</span>' + (hasCandidate ? ddMenuHtml(item, key, value) : '') + '</div>';
        }
        var edit = '<span class="qt-inline-edit" contenteditable="true" spellcheck="false" data-edit="' + esc(key) + '" aria-label="Edit ' + esc(LABELS[key]) + '">' + esc(value) + '</span>';
        var dd = hasCandidate ? '<button type="button" class="dd-btn" data-dd aria-haspopup="true" aria-expanded="false" aria-label="' + esc(alternativeLabel) + '">\u25be</button>' : '';
        var main = '<span class="cell-main">' + edit + dd + '</span>';
        var menu = hasCandidate ? ddMenuHtml(item, key, value) : '';
        if (key === "title") {
            return '<div class="cell cell-title' + (flagged ? " is-flagged" : "") + '">' +
                '<span class="qt-track-title">' + main + '</span>' + menu + '</div>';
        }
        return '<div class="cell' + (isStackedField(key) ? " cell-field" : "") + (flagged ? " is-flagged" : "") + '" data-label="' + esc(LABELS[key]) + '">' + main + menu + '</div>';
    }

    // When the destination folder was never recorded, the user picks one here —
    // but the picker stays hidden until the user actually requests a return for
    // this file (clicks its Return button). Options arrive content-sorted from
    // the server (Atmos folders first for Atmos files, stereo first for stereo
    // files); blocks with a known destination never show a picker.
    function destinationPickerHtml(item) {
        if (item.destinationKnown) return "";
        var options = Array.isArray(item.destinationOptions) ? item.destinationOptions : [];
        if (!options.length) {
            return '<div data-destination-picker hidden><div class="review-missing-note">No destination folder is available for this file. Configure a library folder in Settings, or disregard the file.</div></div>';
        }
        var opts = options.map(function (option) {
            return '<option value="' + esc(option.id) + '"' + (option.contentMatch ? " selected" : "") + '>' + esc(option.label) + '</option>';
        }).join("");
        return '<div data-destination-picker hidden><div class="review-destination">' +
            '<label for="review-dest-' + esc(item.id) + '">Destination folder</label>' +
            '<select class="form-select form-select-sm review-destination-select" id="review-dest-' + esc(item.id) + '" data-destination>' + opts + '</select>' +
            '</div></div>';
    }

    function blockHtml(item) {
        var values = item.current || item.queued || {};
        var cells = numberCellHtml(item, "flagged") + artCellHtml(item, values);
        ORDER.forEach(function (key) { cells += editorCell(item, key, values); });

        var missingNote = item.fileMissing
            ? '<div class="review-missing-note">The flagged file is missing from the review folder.</div>'
            : "";

        // Blocks with highlighted conflicting fields already show why they were
        // flagged. The reason line is only the fallback for blocks with no
        // candidate/conflict data at all (legacy import, provider failure).
        var hasFlagged = Array.isArray(item.flaggedFields) && item.flaggedFields.length > 0;
        var reasonText = String(item.reason || "").trim() || "Flagged for review.";
        var reasonHtml = hasFlagged ? "" : '<div class="review-reason"><span class="review-reason-label">Reason</span><span class="review-reason-text">' + esc(reasonText) + '</span></div>';
        var fingerprintConflict = item.candidateSource === "shazam"
            && reasonText.toLowerCase().indexOf("fingerprint conflicts") >= 0;
        var audioWarning = fingerprintConflict
            ? '<div class="review-reason"><span class="review-reason-label">Fingerprint disagreement</span><span class="review-reason-text">Shazam suggests another track, but this may be a false match (for example, a shared instrumental backing). It does not verify whether vocals are present. Listen to both previews before choosing; changing tags alone will not change the audio and may flag it again.</span></div>'
            : '';

        return '<section class="file-block" data-item-id="' + esc(item.id) + '" aria-label="Flagged file: ' + esc(fieldValue(values, "title")) + '">' +
            reasonHtml + audioWarning +
            '<div class="track-scroll">' +
            '<div class="qt-column-head" aria-hidden="true"><div>#</div><div></div><div>Title</div><div>Artist</div><div>Album</div><div>ISRC</div><div class="head-duration">' + CLOCK + '</div></div>' +
            '<div class="qt-track" aria-label="Queued file (read-only)">' + queuedRow(item) + '</div>' +
            '</div>' +
            '<div class="track-scroll" style="margin-top:16px"><div class="qt-track editor-track" aria-label="Flagged file tags (editable)">' + cells + '</div></div>' +
            missingNote +
            '<div class="review-error" data-error hidden></div>' +
            destinationPickerHtml(item) +
            '<div class="row-actions">' +
            '<span class="spacer"></span>' +
            '<button type="button" class="action-btn action-btn-sm" data-action="return">Return to queue for enrichment</button>' +
            '<button type="button" class="btn-danger action-btn action-btn-sm" data-action="disregard">Disregard file</button>' +
            '</div>' +
            '</section>';
    }

    function closeMenus(exceptMenu) {
        host.querySelectorAll(".dd-menu").forEach(function (m) { if (m !== exceptMenu) m.hidden = true; });
        host.querySelectorAll("[data-dd]").forEach(function (x) {
            var c = x.closest(".cell");
            var m = c ? c.querySelector(".dd-menu") : null;
            if (m !== exceptMenu) x.setAttribute("aria-expanded", "false");
        });
    }

    function decideColumn(cell) {
        if (!cell) return;
        var m = cell.querySelector(".dd-menu");
        if (m) m.remove();
        var d = cell.querySelector("[data-dd]");
        if (d) d.remove();
        cell.classList.remove("is-flagged");
    }

    function showError(block, message) {
        var errorEl = block.querySelector("[data-error]");
        if (!errorEl) return;
        errorEl.textContent = message || "";
        errorEl.hidden = !message;
    }

    function collectEdits(block) {
        var edits = {};
        block.querySelectorAll("[data-edit]").forEach(function (span) {
            edits[span.getAttribute("data-edit")] = span.textContent;
        });
        return edits;
    }

    // Global themed confirmation (app-modal from site.js), like every other
    // destructive action in the app — never the browser's native confirm().
    function confirmDisregard() {
        var message = "Move this file into the review delete folder? It will not be deleted automatically.";
        var ui = window.DeezSpoTag && window.DeezSpoTag.ui;
        if (ui && typeof ui.confirm === "function") {
            return ui.confirm(message, { title: "Disregard file", okText: "Disregard" });
        }
        return Promise.resolve(window.confirm(message));
    }

    function setBusy(block, busy) {
        block.querySelectorAll("[data-action]").forEach(function (button) { button.disabled = busy; });
    }

    function setPreviewControlState(control, state) {
        if (!control) return;
        var row = control.closest(".qt-track");
        var normalized = String(state || "").trim().toLowerCase();
        if (normalized === "requested") {
            control.classList.add("is-starting");
            control.textContent = "pause";
            if (row) row.classList.add("is-playing");
            return;
        }

        control.classList.remove("is-starting");
        if (normalized === "playing") {
            control.setAttribute("playing", "true");
            control.textContent = "pause";
            if (row) row.classList.add("is-playing");
            return;
        }

        control.removeAttribute("playing");
        control.textContent = "play_arrow";
        // A paused row keeps its highlight, matching the tracklist resume affordance.
        if (normalized !== "paused" && row) {
            row.classList.remove("is-playing");
        }
    }

    function stopUnifiedPlayback() {
        var player = window.DeezerUnifiedPlayback;
        if (player && typeof player.stop === "function") {
            var result = player.stop("idle");
            if (result && typeof result.catch === "function") result.catch(function () { });
        }
    }

    // Tracklist-style playback through the app-wide unified player: the queued
    // row previews the originally requested track (Deezer stream/preview URL) and
    // the editor row plays the downloaded flagged file. Each icon toggles its own
    // source; switching rows switches the unified player's source, like track rows.
    function wirePreviewControls(block, item) {
        block.querySelectorAll(".preview-controls").forEach(function (control) {
            function toggle() {
                if (control.classList.contains("is-disabled")) return;
                var player = window.DeezerUnifiedPlayback;
                if (!player || typeof player.play !== "function") {
                    showError(block, "Playback is unavailable.");
                    return;
                }

                var kind = control.getAttribute("data-preview-kind");
                var queued = kind === "queued";
                var request = {
                    page: "activities-review",
                    button: control,
                    key: (queued ? "review-queued:" : "review-flagged:") + item.id,
                    unavailableMessage: queued ? "Queued preview unavailable." : "Playback failed for this file.",
                    onStateChange: function (state) {
                        setPreviewControlState(control, state === "ended" ? "idle" : state);
                    }
                };

                if (queued) {
                    var preview = item.queuedPreview || {};
                    if (preview.previewUrl) request.previewUrl = preview.previewUrl;
                    if (preview.deezerTrackId) request.deezerId = String(preview.deezerTrackId);
                } else {
                    request.resolve = function () {
                        return {
                            url: "/api/review/items/" + encodeURIComponent(item.id) + "/audio",
                            key: request.key
                        };
                    };
                }

                var result = player.play(request);
                if (result && typeof result.catch === "function") {
                    result.catch(function () { setPreviewControlState(control, "idle"); });
                }
            }

            control.addEventListener("click", toggle);
            control.addEventListener("keydown", function (event) {
                if (event.key === "Enter" || event.key === " ") {
                    event.preventDefault();
                    toggle();
                }
            });
        });
    }

    // Return queue: files the user has requested to return. The batch bar sends
    // them all in one request; the server runs one enrichment job per destination
    // folder/profile containing every queued file for that group.
    var returnQueue = new Set();

    function updateReturnBar() {
        var bar = document.getElementById("review-return-bar");
        if (!bar) return;
        var count = returnQueue.size;
        bar.hidden = count === 0;
        var label = bar.querySelector("[data-return-count]");
        if (label) {
            label.textContent = count === 1 ? "1 file queued for return" : count + " files queued for return";
        }
    }

    function setBlockQueued(block, item, queued) {
        var btn = block.querySelector('[data-action="return"]');
        if (queued) {
            returnQueue.add(item.id);
            block.classList.add("is-queued");
            if (btn) btn.textContent = "Queued for return";
        } else {
            returnQueue.delete(item.id);
            block.classList.remove("is-queued");
            if (btn) btn.textContent = "Return to queue for enrichment";
            var picker = block.querySelector("[data-destination-picker]");
            if (picker) picker.hidden = true;
        }
        updateReturnBar();
    }

    function runQueuedReturns() {
        var entries = [];
        var blocksById = {};
        Array.from(returnQueue).forEach(function (id) {
            var block = host.querySelector('[data-item-id="' + id + '"]');
            if (!block) {
                returnQueue.delete(id);
                return;
            }
            blocksById[id] = block;
            var edits = collectEdits(block);
            var destinationSelect = block.querySelector("[data-destination]");
            if (destinationSelect && destinationSelect.value) {
                edits.destinationFolderId = Number(destinationSelect.value);
            }
            edits.id = id;
            entries.push(edits);
        });
        updateReturnBar();
        if (!entries.length) return;

        var bar = document.getElementById("review-return-bar");
        var runBtn = bar ? bar.querySelector("[data-return-run]") : null;
        var clearBtn = bar ? bar.querySelector("[data-return-clear]") : null;
        if (runBtn) runBtn.disabled = true;
        if (clearBtn) clearBtn.disabled = true;
        entries.forEach(function (entry) {
            setBusy(blocksById[entry.id], true);
            showError(blocksById[entry.id], "");
        });

        function done() {
            if (runBtn) runBtn.disabled = false;
            if (clearBtn) clearBtn.disabled = false;
            entries.forEach(function (entry) {
                var block = blocksById[entry.id];
                if (block && block.isConnected) setBusy(block, false);
            });
        }

        // A playing/paused preview streams the flagged file and can hold it
        // open while the server stages returns; stop playback first.
        stopUnifiedPlayback();
        doFetch("/api/review/return-batch", {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({ items: entries })
        }).then(function (response) {
            return response.json().catch(function () { return {}; }).then(function (payload) {
                var jobs = Array.isArray(payload.jobs) ? payload.jobs : [];
                var errors = Array.isArray(payload.errors) ? payload.errors : [];
                var succeeded = false;
                jobs.forEach(function (job) {
                    (job.itemIds || []).forEach(function (id) {
                        succeeded = true;
                        returnQueue.delete(id);
                        var block = blocksById[id];
                        if (block) block.remove();
                    });
                });
                if (succeeded) stopUnifiedPlayback();
                errors.forEach(function (entry) {
                    var block = blocksById[entry.id];
                    if (block) showError(block, entry.error || "The file could not be returned.");
                });
                if (!response.ok && !errors.length) {
                    var message = payload.error || ("Request failed (" + response.status + ").");
                    entries.forEach(function (entry) {
                        if (blocksById[entry.id]) showError(blocksById[entry.id], message);
                    });
                }
                if (!host.querySelector(".file-block")) {
                    host.innerHTML = '<p class="text-muted">No files are waiting for review.</p>';
                }
                updateReturnBar();
            });
        }).catch(function (error) {
            entries.forEach(function (entry) {
                if (blocksById[entry.id]) {
                    showError(blocksById[entry.id], error && error.message ? error.message : "The queued files could not be returned.");
                }
            });
        }).then(done, done);
    }

    function wireReturnBar() {
        var bar = document.getElementById("review-return-bar");
        if (!bar) return;
        var runBtn = bar.querySelector("[data-return-run]");
        var clearBtn = bar.querySelector("[data-return-clear]");
        if (runBtn) runBtn.addEventListener("click", runQueuedReturns);
        if (clearBtn) {
            clearBtn.addEventListener("click", function () {
                Array.from(returnQueue).forEach(function (id) {
                    var block = host.querySelector('[data-item-id="' + id + '"]');
                    if (block) setBlockQueued(block, { id: id }, false);
                });
                returnQueue.clear();
                updateReturnBar();
            });
        }
    }

    function wireBlock(block, item) {
        block.querySelectorAll("[data-dd]").forEach(function (button) {
            button.addEventListener("click", function (e) {
                e.stopPropagation();
                var cell = button.closest(".cell");
                var menu = cell ? cell.querySelector(".dd-menu") : null;
                if (!menu) return;
                var willOpen = menu.hidden;
                closeMenus(willOpen ? menu : null);
                menu.hidden = !willOpen;
                button.setAttribute("aria-expanded", String(willOpen));
            });
        });

        block.querySelectorAll("[data-use]").forEach(function (button) {
            button.addEventListener("click", function () {
                var cell = button.closest(".cell");
                var edit = cell ? cell.querySelector("[data-edit]") : null;
                if (edit) edit.textContent = button.getAttribute("data-use");
                decideColumn(cell);
            });
        });

        block.querySelectorAll("[data-keep]").forEach(function (button) {
            button.addEventListener("click", function () {
                decideColumn(button.closest(".cell"));
            });
        });

        wirePreviewControls(block, item);

        var returnBtn = block.querySelector('[data-action="return"]');
        if (returnBtn) {
            returnBtn.addEventListener("click", function () {
                showError(block, "");
                if (returnQueue.has(item.id)) {
                    setBlockQueued(block, item, false);
                    return;
                }

                // No destination recorded: the picker only appears once the user
                // has requested a return for this file. Pick a folder, then click
                // Return again to queue the file.
                var picker = block.querySelector("[data-destination-picker]");
                if (!item.destinationKnown && picker && picker.hidden) {
                    picker.hidden = false;
                    var destinationSelect = block.querySelector("[data-destination]");
                    if (destinationSelect) destinationSelect.focus();
                    return;
                }

                setBlockQueued(block, item, true);
            });
        }

        var disregardBtn = block.querySelector('[data-action="disregard"]');
        if (disregardBtn) {
            disregardBtn.addEventListener("click", async function () {
                if (!await confirmDisregard()) {
                    return;
                }
                setBusy(block, true);
                showError(block, "");
                doFetch("/api/review/items/" + encodeURIComponent(item.id) + "/disregard", { method: "POST" })
                    .then(function (response) {
                        if (!response.ok) {
                            return readError(response).then(function (message) { throw new Error(message); });
                        }
                        return response.json().catch(function () { return {}; }).then(function () {
                            stopUnifiedPlayback();
                            returnQueue.delete(item.id);
                            updateReturnBar();
                            block.remove();
                            if (!host.querySelector(".file-block")) {
                                host.innerHTML = '<p class="text-muted">No files are waiting for review.</p>';
                            }
                        });
                    })
                    .catch(function (error) {
                        showError(block, error && error.message ? error.message : "The file could not be disregarded.");
                        setBusy(block, false);
                    });
            });
        }
    }

    function normalizeMatchText(value) {
        return String(value || "").toLowerCase().replace(/\s+/g, " ").trim();
    }

    function normalizeIsrc(value) {
        return String(value || "").toUpperCase().replace(/[^A-Z0-9]/g, "");
    }

    // Deep link from a monitored playlist's Review state pill
    // (/Activities?tab=review-content&reviewDeezer=...&reviewIsrc=...):
    // scroll to the matching file's block and flash it so the user lands on
    // exactly the track they clicked.
    function focusReviewTarget(items) {
        var params;
        try {
            params = new URLSearchParams(window.location.search);
        } catch (e) {
            return;
        }
        var deezerId = String(params.get("reviewDeezer") || "").trim();
        var isrc = normalizeIsrc(params.get("reviewIsrc"));
        var title = normalizeMatchText(params.get("reviewTitle"));
        var artist = normalizeMatchText(params.get("reviewArtist"));
        if (!deezerId && !isrc && !title) return;

        function matches(snapshot) {
            if (!snapshot) return false;
            if (isrc && normalizeIsrc(snapshot.isrc) === isrc) return true;
            return title && artist
                && normalizeMatchText(snapshot.title) === title
                && normalizeMatchText(snapshot.artist) === artist;
        }

        var match = null;
        if (deezerId) {
            match = items.find(function (item) {
                return String((item.queuedPreview || {}).deezerTrackId || "").trim() === deezerId;
            }) || null;
        }
        if (!match && isrc) {
            match = items.find(function (item) {
                return matches(item.queued) || matches(item.candidate) || matches(item.current);
            }) || null;
        }
        if (!match && title && artist) {
            match = items.find(function (item) {
                return matches(item.queued) || matches(item.candidate) || matches(item.current);
            }) || null;
        }
        if (!match) return;

        var block = host.querySelector('[data-item-id="' + match.id + '"]');
        if (!block) return;
        block.scrollIntoView({ behavior: "smooth", block: "center" });
        block.classList.add("is-review-target");
        window.setTimeout(function () { block.classList.remove("is-review-target"); }, 3000);
    }

    function refresh() {
        if (!host) return Promise.resolve();
        host.innerHTML = '<p class="text-muted">Loading flagged files\u2026</p>';

        return doFetch("/api/review/items")
            .then(function (response) {
                if (!response.ok) {
                    return readError(response).then(function (message) { throw new Error(message); });
                }
                return response.json();
            })
            .then(function (payload) {
                var items = Array.isArray(payload) ? payload : (payload && payload.items) || [];
                if (items.length === 0) {
                    host.innerHTML = '<p class="text-muted">No files are waiting for review.</p>';
                    return;
                }
                host.innerHTML = items.map(blockHtml).join("");
                host.querySelectorAll(".file-block").forEach(function (block) {
                    var item = items.find(function (candidate) { return candidate.id === block.getAttribute("data-item-id"); });
                    if (item) wireBlock(block, item);
                });
                Array.from(returnQueue).forEach(function (id) {
                    var queuedItem = items.find(function (candidate) { return candidate.id === id; });
                    if (!queuedItem) {
                        returnQueue.delete(id);
                        return;
                    }
                    var queuedBlock = host.querySelector('[data-item-id="' + id + '"]');
                    if (queuedBlock) {
                        queuedBlock.classList.add("is-queued");
                        var queuedBtn = queuedBlock.querySelector('[data-action="return"]');
                        if (queuedBtn) queuedBtn.textContent = "Queued for return";
                    }
                });
                updateReturnBar();
                focusReviewTarget(items);
            })
            .catch(function (error) {
                host.innerHTML = '<p class="text-muted">Flagged files could not be loaded.</p>' +
                    '<p class="review-load-error">' + esc(error && error.message ? error.message : "") + '</p>';
            });
    }

    document.addEventListener("click", function () { closeMenus(null); });

    wireReturnBar();

    window.DeezSpoTagReview = { refresh: refresh };
})();
