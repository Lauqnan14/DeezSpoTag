(() => {
    const section = document.getElementById('discoverySpotlight');
    const stage = document.getElementById('discoveryStage');
    const ambient = document.getElementById('discoveryAmbient');
    const controls = document.getElementById('discoveryControls');
    const hero = document.getElementById('discoveryHero');
    const prefsBtn = document.getElementById('discoveryPrefsBtn');
    const prefsTemplate = document.getElementById('discoveryPrefsTemplate');
    if (!section || !stage || !ambient || !controls || !hero) {
        return;
    }

    const PHASE_ONE_CATEGORIES = ['soundtrack', 'release', 'watchlist', 'catalogue', 'rediscovery', 'genre', 'style', 'mood', 'trending', 'personalized', 'regional', 'recommendation'];
    const state = {
        enabled: section.dataset.discoveryEnabled !== 'false',
        autoRotate: section.dataset.discoveryAutorotate !== 'false',
        rotationSeconds: clampSeconds(Number(section.dataset.discoveryRotationSeconds || 15)),
        categories: new Set(parseCategories(section.dataset.discoveryCategories))
    };
    if (!state.enabled) {
        section.style.display = 'none';
        ambient.style.display = 'none';
        return;
    }

    // First paint is server-rendered: the homepage already contains an
    // active scene (a real candidate from the cached generation, or a
    // "Preparing discoveries" waiting scene on a genuinely cold start).
    // Adopt that candidate as the opening slide instead of blanking the
    // stage while feeds load.
    const serverRenderedScene = stage.querySelector('.hero-scene.active');
    const serverRenderedKey = serverRenderedScene
        ? (serverRenderedScene.dataset.canonicalKey || serverRenderedScene.dataset.feature || '')
        : '';
    let heroRendered = Boolean(serverRenderedScene);
    let clientHeroAdopted = false;

    function clampSeconds(value) {
        return Number.isFinite(value) ? Math.min(60, Math.max(5, Math.round(value))) : 15;
    }

    function parseCategories(raw) {
        const parsed = String(raw || '')
            .split(',')
            .map(value => value.trim().toLowerCase())
            .filter(value => PHASE_ONE_CATEGORIES.includes(value));
        return parsed.length ? parsed : [...PHASE_ONE_CATEGORIES];
    }

    const esc = (value) => String(value ?? '')
        .replace(/&/g, '&amp;')
        .replace(/</g, '&lt;')
        .replace(/>/g, '&gt;')
        .replace(/"/g, '&quot;')
        .replace(/'/g, '&#39;');

    const icon = (name) => {
        const paths = {
            arrow: '<path d="M4 12h15M13 6l6 6-6 6"/>',
            plus: '<path d="M12 5v14M5 12h14"/>',
            left: '<path d="M15 5l-7 7 7 7"/>',
            right: '<path d="M9 5l7 7-7 7"/>',
            pause: '<path d="M9 5v14M15 5v14"/>',
            play: '<path d="M8 5v14l11-7z"/>'
        };
        return `<svg width="14" height="14" viewBox="0 0 24 24" fill="${name === 'play' ? 'currentColor' : 'none'}" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">${paths[name] || ''}</svg>`;
    };

    const reducedMotionQuery = window.matchMedia('(prefers-reduced-motion: reduce)');
    let queue = [];
    let index = 0;
    let elapsedMs = 0;
    let lastTickAt = null;
    let pausedManual = false;
    let focusing = false;
    let dialogOpen = false;
    let transitionSeq = 0;
    let renderPending = false;
    const palettes = new Map();
    const readyCache = new Map();
    const focalCache = new Map();
    // Watch history and the held set are server-owned (per user, per
    // generation). This script only displays the server's queue and
    // reports impressions; the two keys below exist solely for the
    // one-time migration of pre-server device history, after which they
    // are removed.
    const legacyHistoryKey = 'discovery-spotlight-history-v1';
    const legacyGenerationKey = 'discovery-spotlight-generation-v1';
    let currentGenerationId = section.dataset.discoveryGeneration || '';
    const reportedImpressions = new Set();

    function csrfHeaders() {
        const headers = { 'Content-Type': 'application/json' };
        const token = document.querySelector('meta[name="deezspotag-csrf-token"]')?.content;
        if (token) headers['X-CSRF-TOKEN'] = token;
        return headers;
    }

    function recordImpression(candidate) {
        const canonicalKey = candidate?.canonicalKey || candidate?.id || '';
        if (!canonicalKey || !currentGenerationId) return;
        const reportKey = `${currentGenerationId}|${canonicalKey}`;
        if (reportedImpressions.has(reportKey)) return;
        reportedImpressions.add(reportKey);
        fetch('/api/discovery-spotlight/impressions', {
            method: 'POST',
            headers: csrfHeaders(),
            body: JSON.stringify({ generationId: currentGenerationId, canonicalKey }),
            keepalive: true
        }).then(response => {
            if (!response.ok) reportedImpressions.delete(reportKey);
        }).catch(() => { reportedImpressions.delete(reportKey); });
    }

    async function migrateLegacyHistory() {
        let keys = [];
        try {
            const parsed = JSON.parse(window.localStorage.getItem(legacyHistoryKey) || '[]');
            keys = Array.isArray(parsed) ? parsed.filter(value => typeof value === 'string') : [];
        } catch {
            keys = [];
        }
        if (!keys.length) {
            try {
                window.localStorage.removeItem(legacyHistoryKey);
                window.localStorage.removeItem(legacyGenerationKey);
            } catch { /* best-effort cleanup */ }
            return;
        }
        if (!currentGenerationId) return;
        try {
            const response = await fetch('/api/discovery-spotlight/import-legacy', {
                method: 'POST',
                headers: csrfHeaders(),
                body: JSON.stringify({ generationId: currentGenerationId, keys: keys.slice(0, 500) })
            });
            if (response.ok) {
                window.localStorage.removeItem(legacyHistoryKey);
                window.localStorage.removeItem(legacyGenerationKey);
            }
        } catch {
            // Keep legacy keys and retry next load; server history is
            // authoritative once the import lands.
        }
    }

    // ------------------------------------------------------------------
    // Artwork palette extraction (actual pixels, never preset colors)
    // ------------------------------------------------------------------

    function proxyPaletteUrl(url) {
        if (!url) return null;
        if (url.startsWith('/')) return url;
        try {
            const parsed = new URL(url);
            const host = parsed.hostname.toLowerCase();
            const allowed = host === 'i.scdn.co'
                || host === 'image-cdn-ak.spotifycdn.com'
                || host === 'pickasso.spotifycdn.com'
                || host === 'e-cdns-images.dzcdn.net'
                || host === 'cdns-images.dzcdn.net'
                || host === 'i.ytimg.com'
                || host === 'lh3.googleusercontent.com'
                || host.endsWith('.mzstatic.com');
            return allowed ? `/api/externalimages?url=${encodeURIComponent(url)}` : null;
        } catch {
            return null;
        }
    }

    function rgbToHsl(r, g, b) {
        r /= 255; g /= 255; b /= 255;
        const max = Math.max(r, g, b);
        const min = Math.min(r, g, b);
        const d = max - min;
        const l = (max + min) / 2;
        let h = 0;
        const s = d ? d / (1 - Math.abs(2 * l - 1)) : 0;
        if (d) {
            h = max === r ? ((g - b) / d + 6) % 6 : max === g ? (b - r) / d + 2 : (r - g) / d + 4;
            h *= 60;
        }
        return [h, s, l];
    }

    function analyzeArtwork(img) {
        const canvas = document.createElement('canvas');
        canvas.width = 64;
        canvas.height = 64;
        const ctx = canvas.getContext('2d', { willReadFrequently: true });
        if (!ctx) return null;
        try {
            ctx.drawImage(img, 0, 0, 64, 64);
            const data = ctx.getImageData(0, 0, 64, 64).data;
            const bins = Array.from({ length: 24 }, () => ({ weight: 0, hx: 0, hy: 0, s: 0, l: 0 }));
            for (let i = 0; i < data.length; i += 4) {
                if (data[i + 3] < 160) continue;
                const [h, s, l] = rgbToHsl(data[i], data[i + 1], data[i + 2]);
                if (s < .15 || l < .075 || l > .91) continue;
                const w = (.35 + s * .65) * Math.sin(Math.PI * l);
                const bin = bins[Math.floor(h / 15) % 24];
                bin.weight += w;
                bin.hx += Math.cos(h * Math.PI / 180) * w;
                bin.hy += Math.sin(h * Math.PI / 180) * w;
                bin.s += s * w;
                bin.l += l * w;
            }
            return bins;
        } catch {
            return null;
        }
    }

    async function loadImage(url) {
        const img = new Image();
        img.crossOrigin = 'anonymous';
        img.src = url;
        let timeout;
        try {
            await Promise.race([
                img.decode(),
                new Promise((_, reject) => { timeout = setTimeout(() => reject(new Error('image timeout')), 5000); })
            ]);
            return img;
        } catch {
            return null;
        } finally {
            clearTimeout(timeout);
        }
    }

    async function paletteBinsFor(url) {
        const proxy = proxyPaletteUrl(url);
        if (!proxy) return null;
        if (!palettes.has(proxy)) {
            palettes.set(proxy, loadImage(proxy).then(img => img ? analyzeArtwork(img) : null));
        }
        return palettes.get(proxy);
    }

    async function paletteFor(candidate) {
        const keys = [...new Set([candidate.backdropUrl, candidate.artworkUrl, ...(candidate.collageUrls || [])].filter(Boolean))];
        const bins = Array.from({ length: 24 }, () => ({ weight: 0, hx: 0, hy: 0, s: 0, l: 0 }));
        let any = false;
        const samples = await Promise.all(keys.map(paletteBinsFor));
        for (const palette of samples) {
            if (!palette) continue;
            any = true;
            for (let i = 0; i < 24; i++) {
                for (const k in bins[i]) bins[i][k] += palette[i][k];
            }
        }
        if (!any) {
            return { tone: 'var(--primary-color)', alt: 'var(--secondary-color)', light: 'var(--text-primary)' };
        }

        const smooth = bins.map((bin, i) => {
            const out = { ...bin };
            for (const j of [(i + 23) % 24, (i + 1) % 24]) {
                for (const k in out) out[k] += bins[j][k] * .5;
            }
            return out;
        });
        const sorted = smooth.map((bin, i) => ({ ...bin, i })).sort((a, b) => b.weight - a.weight);
        const a = sorted[0];
        if (!a.weight) {
            return { tone: 'var(--primary-color)', alt: 'var(--secondary-color)', light: 'var(--text-primary)' };
        }
        const b = sorted.find(item => Math.min(Math.abs(a.i - item.i), 24 - Math.abs(a.i - item.i)) >= 3 && item.weight >= a.weight * .18) || a;
        const hue = (x) => (Math.atan2(x.hy, x.hx) * 180 / Math.PI + 360) % 360;
        const color = (x, l) => `hsl(${hue(x).toFixed(1)} ${Math.min(83, Math.max(38, x.s / x.weight * 100)).toFixed(0)}% ${l}%)`;
        return {
            tone: color(a, Math.max(30, Math.min(53, a.l / a.weight * 100))),
            alt: color(b, 42),
            light: color(a, 81)
        };
    }

    function ensureReady(candidate) {
        const key = candidate.canonicalKey || candidate.id;
        if (!readyCache.has(key)) {
            readyCache.set(key, paletteFor(candidate));
        }
        return readyCache.get(key);
    }

    // Face/subject focal point for the bleed crop. The reference bleed
    // only works if the subject's face stays in frame, so identify it
    // per artwork instead of relying on fixed crop positions.
    function focalPointFor(candidate) {
        const key = candidate.canonicalKey || candidate.id;
        if (!focalCache.has(key)) {
            let timeout;
            const focal = Promise.race([
                computeFocalPoint(candidate).catch(() => null),
                new Promise(resolve => { timeout = setTimeout(() => resolve(null), 5000); })
            ]).finally(() => clearTimeout(timeout));
            focalCache.set(key, focal);
        }
        return focalCache.get(key);
    }

    // pico.js (nenadmarkus/picojs, MIT): a ~200-line cascade classifier
    // runtime with no ML framework. The facefinder cascade binary is the
    // same one already used by the repository's Go facecrop tool. Both
    // are lazy-loaded once and cached for the session.
    let picoDetectorPromise = null;
    function loadPicoDetector() {
        if (!picoDetectorPromise) {
            picoDetectorPromise = (async () => {
                if (!window.pico) {
                    await new Promise((resolve, reject) => {
                        const script = document.createElement('script');
                        script.src = '/js/vendor/pico.js';
                        script.onload = resolve;
                        script.onerror = () => reject(new Error('pico.js failed to load'));
                        document.head.appendChild(script);
                    });
                }
                const response = await fetch('/js/vendor/facefinder.bin');
                if (!response.ok) throw new Error('facefinder cascade failed to load');
                const bytes = new Int8Array(await response.arrayBuffer());
                return window.pico.unpack_cascade(bytes);
            })();
            picoDetectorPromise.catch(() => { picoDetectorPromise = null; });
        }
        return picoDetectorPromise;
    }

    async function detectFaceWithPico(img) {
        const classifyRegion = await loadPicoDetector();
        const maxDim = 640;
        const scale = Math.min(1, maxDim / Math.max(img.naturalWidth, img.naturalHeight));
        const width = Math.max(1, Math.round(img.naturalWidth * scale));
        const height = Math.max(1, Math.round(img.naturalHeight * scale));
        const canvas = document.createElement('canvas');
        canvas.width = width;
        canvas.height = height;
        const ctx = canvas.getContext('2d', { willReadFrequently: true });
        if (!ctx) return null;
        ctx.drawImage(img, 0, 0, width, height);
        const rgba = ctx.getImageData(0, 0, width, height).data;
        const gray = new Uint8Array(width * height);
        for (let i = 0; i < gray.length; i++) {
            const offset = i * 4;
            gray[i] = (2 * rgba[offset] + 7 * rgba[offset + 1] + rgba[offset + 2]) / 10;
        }
        let detections = window.pico.run_cascade(
            { pixels: gray, nrows: height, ncols: width, ldim: width },
            classifyRegion,
            {
                shiftfactor: 0.1,
                minsize: Math.max(20, Math.round(Math.min(width, height) * 0.1)),
                maxsize: Math.max(width, height),
                scalefactor: 1.1
            });
        detections = window.pico.cluster_detections(detections, 0.2);
        // pico cluster scores for real faces are small (single digits to
        // low tens); the old >50 gate rejected every genuine detection and
        // left only the skin heuristic. Faces live in the upper frame, so
        // reject low clusters centred in the lower frame (torso/leg false
        // positives) as well.
        const usable = detections
            .filter(detection => detection[3] >= 3 && ((detection[0] + (detection[2] / 2)) / height) <= 0.7)
            .sort((a, b) => b[3] - a[3]);
        if (!usable.length) return null;
        const [row, col, size] = usable[0];
        return { fx: (col + (size / 2)) / width, fy: (row + (size / 2)) / height };
    }

    // Space-aware focal placement: given the detected face centre as
    // fractions of the source image, the source's natural size, and the
    // actual bleed box, compute the object-position percentages that
    // put the face at a target spot inside the box under object-fit:
    // cover. Cover scales the image by max(boxW/imgW, boxH/imgH); the
    // axis with overflow is displaced by p% of that overflow, so
    // p = (faceScaled - target*box) / overflow (clamped to 0-100).
    // Without a detected face the fallback shows the top of tall
    // images (heads live there; a mid-frame default crops them out).
    function applyFocalPoint(scene, focal) {
        if (!scene || !focal?.width || !focal?.height) return;
        scene._heroFocal = focal;
        const artbg = scene.querySelector('.hero-artbg');
        let boxW = artbg?.clientWidth || 0;
        let boxH = artbg?.clientHeight || 0;
        if ((!boxW || !boxH) && hero) {
            // Detached scene (placed before it joins the stage so the
            // first paint already has the final crop): derive the
            // bleed box from the hero's fixed size and the CSS widths.
            if (matchMedia('(max-width: 640px)').matches) {
                boxW = hero.clientWidth;
                boxH = 340;
            } else {
                boxW = Math.min(hero.clientWidth * (scene.classList.contains('cinema') ? 0.60 : 0.57), 640);
                boxH = hero.clientHeight + 72;
            }
        }
        if (!boxW || !boxH) return;
        const scale = Math.max(boxW / focal.width, boxH / focal.height);
        const scaledW = focal.width * scale;
        const scaledH = focal.height * scale;
        const place = (fraction, scaled, box, target, fallback) => {
            const overflow = scaled - box;
            if (fraction == null || overflow <= 1) return fallback;
            return Math.min(100, Math.max(0, (((fraction * scaled) - (target * box)) / overflow) * 100));
        };
        const x = place(focal.fx, scaledW, boxW, 0.72, scaledW - boxW > 1 ? 72 : 50);
        const y = place(focal.fy, scaledH, boxH, 0.30, scaledH - boxH > 1 ? 6 : 50);
        scene.style.setProperty('--art-focus-x', `${x}%`);
        scene.style.setProperty('--art-focus-y', `${y}%`);
    }

    async function computeFocalPoint(candidate) {
        const url = candidate.backdropUrl || candidate.artworkUrl || '';
        if (!url) return null;
        const src = url.startsWith('/') ? url : (proxyPaletteUrl(url) || url);
        const img = await loadImage(src);
        if (!img || !img.naturalWidth) return null;
        const size = { width: img.naturalWidth, height: img.naturalHeight };
        const noFace = { fx: null, fy: null, ...size };

        // Native detection when the browser offers it.
        try {
            if (typeof window.FaceDetector === 'function') {
                const faces = await new window.FaceDetector({ fastMode: true }).detect(img);
                const usable = (faces || []).filter(face => face.boundingBox);
                if (usable.length) {
                    usable.sort((a, b) => (b.boundingBox.width * b.boundingBox.height) - (a.boundingBox.width * a.boundingBox.height));
                    const box = usable[0].boundingBox;
                    return {
                        fx: (box.x + (box.width / 2)) / img.naturalWidth,
                        fy: (box.y + (box.height / 2)) / img.naturalHeight,
                        ...size
                    };
                }
            }
        } catch {
            // Fall through to pico.js below.
        }

        try {
            const picoFace = await detectFaceWithPico(img);
            if (picoFace) return { ...picoFace, ...size };
        } catch {
            // Fall through to the pixel heuristic below.
        }

        // Fallback: the uppermost substantial skin-tone band on a
        // downscaled copy (hairline/forehead first). Averaging every
        // skin pixel in the top frame lets hands/neck drag the point
        // down and crop the face out; the warm-tone condition (g >= b)
        // also stops pink/red background washes, which pass the plain
        // Cb/Cr skin test, from counting as skin.
        try {
            const px = 96;
            const canvas = document.createElement('canvas');
            canvas.width = px;
            canvas.height = px;
            const ctx = canvas.getContext('2d', { willReadFrequently: true });
            if (!ctx) return noFace;
            ctx.drawImage(img, 0, 0, px, px);
            const data = ctx.getImageData(0, 0, px, px).data;
            const rowCounts = new Array(px).fill(0);
            const rowSumX = new Array(px).fill(0);
            for (let y = 0; y < px; y++) {
                for (let x = 0; x < px; x++) {
                    const i = ((y * px) + x) * 4;
                    const r = data[i];
                    const g = data[i + 1];
                    const b = data[i + 2];
                    const a = data[i + 3];
                    if (a < 200) continue;
                    const luminance = (0.299 * r) + (0.587 * g) + (0.114 * b);
                    const cb = 128 - (0.168 * r) - (0.331 * g) + (0.5 * b);
                    const cr = 128 + (0.5 * r) - (0.419 * g) - (0.081 * b);
                    const isSkin = luminance > 55 && cb > 74 && cb < 142 && cr > 122 && cr < 188 && r > b && r >= g && g >= b;
                    if (!isSkin) continue;
                    rowCounts[y]++;
                    rowSumX[y] += x;
                }
            }
            const bandStart = rowCounts.findIndex((count, row) => row < px * 0.6 && count >= px * 0.08);
            if (bandStart < 0) return noFace;
            let count = 0;
            let sumX = 0;
            let sumY = 0;
            const bandEnd = Math.min(px, bandStart + Math.round(px * 0.23));
            for (let row = bandStart; row < bandEnd; row++) {
                count += rowCounts[row];
                sumX += rowSumX[row];
                sumY += row * rowCounts[row];
            }
            if (count < (px * px * 0.006)) return noFace;
            return {
                fx: sumX / (count * px),
                fy: sumY / (count * px),
                ...size
            };
        } catch {
            return noFace;
        }
    }

    // ------------------------------------------------------------------
    // Rendering
    // ------------------------------------------------------------------

    function transitionLayer(parent, layer, immediate) {
        const reduce = reducedMotionQuery.matches;
        for (const old of [...parent.children]) {
            if (!old.classList.contains('active') || immediate || reduce) {
                old.remove();
                continue;
            }
            old.classList.remove('active');
            old.inert = true;
            old.setAttribute('aria-hidden', 'true');
            setTimeout(() => old.remove(), 1150);
        }
        parent.append(layer);
        if (immediate || reduce) {
            layer.classList.add('active');
        } else {
            void layer.offsetWidth;
            layer.classList.add('active');
        }
    }

    // Hero height is fixed in CSS (viewport-derived, reserving room for
    // the four Trending rows) and slides clamp their copy to fit it, so
    // rendering a slide never moves the footer controls or the sections
    // below. This only flags the
    // rare slide whose copy still overflows the fixed height; CSS then
    // hides the source meta instead of the stage ever resizing.
    function fitHeroContent() {
        hero.classList.remove('hero-compact');
        // Re-place the active artwork face for the current box size;
        // the bleed box changes with viewport width/height.
        const activeScene = stage.querySelector('.hero-scene.active');
        applyFocalPoint(activeScene, activeScene?._heroFocal);
        if (matchMedia('(max-width: 640px)').matches) return;
        const content = activeScene?.querySelector('.hero-content');
        if (content && content.scrollHeight > content.clientHeight + 4) {
            hero.classList.add('hero-compact');
        }
    }

    function actionAnchor(action, primary) {
        const glyph = primary ? icon('arrow') : icon('plus');
        if (action.youtubeId) {
            // In-app YouTube playback, same workflow as the home cards.
            return `<button type="button" class="${primary ? 'primary' : 'secondary'}" data-discovery-youtube-id="${esc(action.youtubeId)}" data-track-title="${esc(action.trackTitle || '')}" data-track-artist="${esc(action.trackArtist || '')}" data-cover="${esc(action.coverUrl || '')}">${primary ? '' : glyph}${esc(action.label)}${primary ? glyph : ''}</button>`;
        }
        const external = action.external ? ' target="_blank" rel="noopener noreferrer"' : '';
        return `<a class="${primary ? 'primary' : 'secondary'}" href="${esc(action.href)}"${external}>${primary ? '' : glyph}${esc(action.label)}${primary ? glyph : ''}</a>`;
    }

    function renderControls() {
        if (!queue.length) {
            controls.innerHTML = '';
            return;
        }
        controls.innerHTML = `
            <div class="hero-controls">
                <span class="hero-slidecount">${String(index + 1).padStart(2, '0')} / ${String(queue.length).padStart(2, '0')}</span>
                <button type="button" class="discovery-iconbutton" data-action="prev" aria-label="Previous discovery">${icon('left')}</button>
                <button type="button" class="discovery-iconbutton" data-action="pause" aria-label="${pausedManual ? 'Resume rotation' : 'Pause rotation'}">${icon(pausedManual ? 'play' : 'pause')}</button>
                <button type="button" class="discovery-iconbutton" data-action="next" aria-label="Next discovery">${icon('right')}</button>
            </div>`;
    }

    async function renderHero(immediate = false) {
        const seq = ++transitionSeq;
        renderPending = true;
        const candidate = queue[index];
        if (!candidate) {
            stage.innerHTML = '<div class="discovery-empty">No eligible discoveries right now. Enable more categories in Preferences.</div>';
            ambient.replaceChildren();
            controls.innerHTML = '';
            renderPending = false;
            return;
        }

        // Render first, enhance after: palette extraction and face
        // detection run in the background and are applied to this scene
        // when they land, so a slow or hung artwork can never blank the
        // hero or stall rotation.
        const defaultPalette = { tone: 'var(--primary-color)', alt: 'var(--secondary-color)', light: 'var(--text-primary)' };
        const palettePromise = ensureReady(candidate).catch(() => defaultPalette);
        const focalPromise = focalPointFor(candidate);

        const applyPalette = (el, palette) => {
            el.style.setProperty('--art-tone', palette.tone);
            el.style.setProperty('--art-alt', palette.alt);
            el.style.setProperty('--art-light', palette.light);
        };

        const glow = document.createElement('div');
        glow.className = 'discovery-ambient-layer';
        applyPalette(glow, defaultPalette);
        transitionLayer(ambient, glow, immediate);

        const scene = document.createElement('div');
        const layout = ['cinema', 'collage'].includes(candidate.layout) ? candidate.layout : '';
        scene.className = `hero-scene ${layout}`.trim();
        scene.dataset.feature = candidate.id;
        applyPalette(scene, defaultPalette);
        const backdrop = candidate.backdropUrl || candidate.artworkUrl || '';
        // Reference bleed: standard/cinema artwork is rendered once, by
        // the sharp right-edge bleed layer. Only collages need the
        // separate mosaic element; a lone collage image falls back to
        // the primary artwork.
        const visualUrls = layout === 'collage'
            ? (candidate.collageUrls?.length
                ? candidate.collageUrls.slice(0, 4)
                : (candidate.artworkUrl ? [candidate.artworkUrl] : []))
            : [];
        const actions = (candidate.actions || []).map((action, i) => actionAnchor(action, i === 0)).join('');
        scene.innerHTML = `
            ${backdrop ? `<div class="hero-artbg"><img src="${esc(backdrop)}" alt="" onerror="this.parentElement.style.display='none'"></div>` : ''}
            <div class="hero-content">
                ${candidate.eyebrow ? `<p class="hero-eyebrow">${esc(candidate.eyebrow)}</p>` : ''}
                <h3>${esc(candidate.title)}</h3>
                ${candidate.subtitle ? `<p class="hero-sub">${esc(candidate.subtitle)}</p>` : ''}
                ${candidate.description ? `<p class="hero-desc">${esc(candidate.description)}</p>` : ''}
                ${actions ? `<div class="hero-actions">${actions}</div>` : ''}
                ${candidate.sourceLabel ? `<div class="hero-meta">${esc(candidate.sourceLabel)}</div>` : ''}
            </div>
            ${visualUrls.length ? `<div class="hero-visual">${visualUrls.map(url => `<img src="${esc(url)}" alt="${esc(candidate.title)} artwork" onerror="this.style.display='none'">`).join('')}</div>` : ''}`;
        // Place the artwork before it becomes visible: wait briefly
        // for the (usually preloaded) focal point so the incoming
        // slide never paints at the CSS default crop and then jumps.
        const focalValue = await Promise.race([
            focalPromise,
            new Promise(resolve => setTimeout(() => resolve(null), 350))
        ]);
        if (seq !== transitionSeq) {
            renderPending = false;
            return;
        }
        if (focalValue) applyFocalPoint(scene, focalValue);
        transitionLayer(stage, scene, immediate);
        fitHeroContent();
        renderControls();
        recordImpression(candidate);
        elapsedMs = 0;
        renderPending = false;

        void palettePromise.then(palette => {
            if (seq !== transitionSeq) return;
            applyPalette(glow, palette);
            applyPalette(scene, palette);
        }).catch(() => {});
        // Late focal arrival (slower than the pre-activation wait):
        // apply it whenever it lands; normally already placed above.
        void focalPromise.then(focal => {
            if (seq !== transitionSeq) return;
            applyFocalPoint(scene, focal);
        }).catch(() => {});

        preloadNeighborSlides();
    }

    // Warm the browser cache for the *display* image URL of the next slide.
    // Palette analysis loads a proxied copy, which does not cache-warm the
    // direct <img> URL; without this a slow CDN image leaves the incoming
    // slide visibly blank during its crossfade.
    const displayPreloads = [];
    function preloadDisplayArtwork(candidate) {
        const urls = new Set([
            candidate.backdropUrl || candidate.artworkUrl || '',
            ...((candidate.collageUrls || []).slice(0, 4))
        ]);
        for (const url of urls) {
            if (!url) continue;
            const preloader = new Image();
            preloader.src = url;
            displayPreloads.push(preloader);
        }
        while (displayPreloads.length > 12) displayPreloads.shift();
    }

    // Warm both neighbours (arrows only ever move one slide) so their
    // focal placement and display artwork are ready before the user
    // navigates — no crop jump or blank flash on arrival.
    function preloadNeighborSlides() {
        if (queue.length <= 1) return;
        for (const offset of [-1, 1]) {
            const neighbor = queue[(index + offset + queue.length) % queue.length];
            void focalPointFor(neighbor);
            void ensureReady(neighbor);
            preloadDisplayArtwork(neighbor);
        }
    }

    function adoptServerRenderedScene(candidate) {
        const scene = stage.querySelector('.hero-scene.active');
        if (!scene || (scene.dataset.canonicalKey || scene.dataset.feature) !==
            (candidate.canonicalKey || candidate.id)) return false;
        const seq = ++transitionSeq;
        clientHeroAdopted = true;
        heroRendered = true;
        fitHeroContent();
        renderControls();
        recordImpression(candidate);
        elapsedMs = 0;
        // Never remove/recreate the first scene. Enhance its own artwork
        // asynchronously, just like a client-rendered scene.
        void ensureReady(candidate).then(palette => {
            if (seq !== transitionSeq) return;
            const glow = document.createElement('div');
            glow.className = 'discovery-ambient-layer';
            for (const [property, value] of Object.entries({
                '--art-tone': palette.tone,
                '--art-alt': palette.alt,
                '--art-light': palette.light
            })) {
                scene.style.setProperty(property, value);
                glow.style.setProperty(property, value);
            }
            transitionLayer(ambient, glow, true);
        }).catch(() => {});
        void focalPointFor(candidate).then(focal => {
            if (seq !== transitionSeq) return;
            applyFocalPoint(scene, focal);
        }).catch(() => {});
        preloadNeighborSlides();
        return true;
    }

    globalThis.addEventListener('resize', fitHeroContent);
    if (document.fonts?.ready) void document.fonts.ready.then(fitHeroContent);

    function move(delta) {
        if (!queue.length) return;
        index = (index + delta + queue.length) % queue.length;
        elapsedMs = 0;
        void renderHero(false);
    }

    function canAutoRotate() {
        return state.enabled
            && state.autoRotate
            && !pausedManual
            && !focusing
            && !dialogOpen
            && !document.hidden
            && !reducedMotionQuery.matches
            && queue.length > 1
            && !renderPending;
    }

    function tick(now) {
        if (lastTickAt !== null) {
            const delta = now - lastTickAt;
            if (canAutoRotate()) {
                elapsedMs += delta;
                const total = state.rotationSeconds * 1000;
                if (elapsedMs >= total) {
                    move(1);
                }
            }
        }
        lastTickAt = now;
        requestAnimationFrame(tick);
    }

    // ------------------------------------------------------------------
    // Client-side generators from existing cached home feeds
    // ------------------------------------------------------------------

    async function fetchJson(url, timeoutMs = 0) {
        let controller = null;
        let timeout = null;
        if (timeoutMs > 0 && typeof AbortController === 'function') {
            controller = new AbortController();
            timeout = setTimeout(() => controller.abort(), timeoutMs);
        }
        try {
            const response = await fetch(url, { cache: 'no-store', signal: controller?.signal });
            if (!response.ok) throw new Error(`HTTP ${response.status}`);
            return response.json();
        } finally {
            if (timeout) clearTimeout(timeout);
        }
    }

    // The server owns the held 4-hour generation, its expiry and quiet
    // hours. This loop only re-checks the server: at the response's
    // next-check time (expiry, or 06:00 during quiet hours), with a 5
    // minute safety heartbeat. Cold-cache polling (4s) only bridges the
    // first background build.
    const REFRESH_INTERVAL_MS = 5 * 60 * 1000;
    const COLD_POLL_MS = 4000;
    const MAX_COLD_POLLS = 15;
    let refreshTimer = null;
    let coldPolls = 0;
    let lastLoadAtMs = 0;
    // heroRendered/clientHeroAdopted are initialised from the
    // server-rendered first paint near the top of this script.

    function scheduleNextLoad(delayMs) {
        if (refreshTimer) clearTimeout(refreshTimer);
        refreshTimer = setTimeout(
            () => { void loadCandidates({ preserve: true }); },
            delayMs);
    }

    function delayUntilNextCheck(nextCheckAtUtc) {
        const target = Date.parse(nextCheckAtUtc || '');
        if (!Number.isFinite(target)) return REFRESH_INTERVAL_MS;
        const delay = target - Date.now();
        if (delay <= 0) return Math.min(REFRESH_INTERVAL_MS, 30000);
        return Math.min(delay, REFRESH_INTERVAL_MS);
    }

    // Adopt a freshly built queue without disturbing the visible slide:
    // the server-rendered candidate opens the first client queue, a
    // preserved slide stays put across refreshes (controls only), and a
    // genuinely new first slide renders immediately.
    async function adoptQueue(nextQueue, preserveKey, generationChanged = false) {
        queue = nextQueue;
        const wanted = preserveKey || (!generationChanged && !clientHeroAdopted && serverRenderedKey ? serverRenderedKey : null);
        const found = wanted
            ? queue.findIndex(candidate => (candidate.canonicalKey || candidate.id) === wanted)
            : -1;
        if (found >= 0) {
            index = found;
            if (!clientHeroAdopted) {
                if (!adoptServerRenderedScene(queue[index])) {
                    await renderHero(true);
                    clientHeroAdopted = true;
                    heroRendered = true;
                }
            } else {
                renderControls();
            }
            return;
        }
        if (!clientHeroAdopted) {
            index = 0;
            await renderHero(true);
            clientHeroAdopted = true;
            heroRendered = true;
            return;
        }
        index = generationChanged ? 0 : Math.min(index, queue.length - 1);
        await renderHero(false);
    }

    async function loadCandidates(options = {}) {
        const preserve = options.preserve === true;
        lastLoadAtMs = Date.now();
        if (!clientHeroAdopted) {
            await migrateLegacyHistory();
        }
        const [server] = await Promise.allSettled([
            fetchJson('/api/discovery-spotlight')
        ]);
        if (server.status === 'rejected') {
            // Keep whatever is on screen (including the server-rendered
            // waiting scene); retry on the normal heartbeat.
            scheduleNextLoad(REFRESH_INTERVAL_MS);
            return;
        }

        const response = server.value || {};
        const candidates = Array.isArray(response.candidates) ? response.candidates : [];
        const responseGenerationId = String(response.generationId || '');
        const generationChanged = Boolean(
            clientHeroAdopted && currentGenerationId && responseGenerationId
            && responseGenerationId !== currentGenerationId);
        if (responseGenerationId) {
            currentGenerationId = responseGenerationId;
        }
        const activeKeyBefore = preserve && heroRendered && !generationChanged
            ? (queue[index]?.canonicalKey || queue[index]?.id || serverRenderedKey || null)
            : null;

        if (!candidates.length) {
            if (queue.length) {
                scheduleNextLoad(delayUntilNextCheck(response.nextCheckAtUtc || response.expiresAtUtc));
                return;
            }
            // No generation yet. The server-rendered waiting scene stays
            // visible (never blank) while cold polls run; once exhausted a
            // visible unavailable message replaces it instead of hiding.
            section.style.display = '';
            ambient.style.display = '';
            if (coldPolls < MAX_COLD_POLLS) {
                coldPolls++;
                scheduleNextLoad(COLD_POLL_MS);
            } else {
                await renderHero(true);
                scheduleNextLoad(REFRESH_INTERVAL_MS);
            }
            return;
        }

        section.style.display = '';
        ambient.style.display = '';
        await adoptQueue(
            candidates,
            generationChanged ? null : (queue[index]?.canonicalKey || queue[index]?.id || activeKeyBefore),
            generationChanged);

        if (response.stale === true && coldPolls < MAX_COLD_POLLS) {
            // A replacement generation is building (or quiet hours defer
            // it): short-poll until the fresh generation lands, unless the
            // server's next-check is further away (quiet end).
            coldPolls++;
            scheduleNextLoad(Math.max(COLD_POLL_MS, Math.min(delayUntilNextCheck(response.nextCheckAtUtc || response.expiresAtUtc), REFRESH_INTERVAL_MS)));
        } else {
            coldPolls = 0;
            scheduleNextLoad(delayUntilNextCheck(response.nextCheckAtUtc || response.expiresAtUtc));
        }
    }

    // ------------------------------------------------------------------
    // Events + preferences
    // ------------------------------------------------------------------

    stage.addEventListener('click', (event) => {
        const button = event.target.closest('[data-discovery-youtube-id]');
        if (!button) return;
        event.preventDefault();
        globalThis.HomeViewHelpers?.playYouTubeBrowse(button);
    });

    // Pointer clicks retain DOM focus on the controls; only keyboard-visible
    // focus should pause rotation. The explicit pause control is still available.
    hero.addEventListener('focusin', (event) => { focusing = event.target.matches(':focus-visible'); });
    hero.addEventListener('focusout', (event) => {
        if (!hero.contains(event.relatedTarget)) focusing = false;
    });
    hero.addEventListener('keydown', (event) => {
        if (event.target.closest('a,button,input,select,textarea')) return;
        if (event.key === 'ArrowRight') { event.preventDefault(); move(1); }
        if (event.key === 'ArrowLeft') { event.preventDefault(); move(-1); }
    });
    controls.addEventListener('click', (event) => {
        const button = event.target.closest('[data-action]');
        if (!button) return;
        if (button.dataset.action === 'prev') move(-1);
        if (button.dataset.action === 'next') move(1);
        if (button.dataset.action === 'pause') {
            pausedManual = !pausedManual;
            renderControls();
        }
    });
    document.addEventListener('visibilitychange', () => {
        lastTickAt = null;
        // Returning to a stale tab refreshes immediately instead of waiting
        // for the next periodic slot. The held 4-hour set is only replaced
        // when the generation has actually rolled over.
        if (!document.hidden && heroRendered && Date.now() - lastLoadAtMs > REFRESH_INTERVAL_MS) {
            void loadCandidates({ preserve: true });
        }
    });

    function populatePrefsDialog() {
        const enabled = document.getElementById('discoveryPrefEnabled');
        const autoRotate = document.getElementById('discoveryPrefAutoRotate');
        const seconds = document.getElementById('discoveryPrefRotationSeconds');
        if (enabled) enabled.checked = state.enabled;
        if (autoRotate) autoRotate.checked = state.autoRotate;
        if (seconds) seconds.value = String(state.rotationSeconds);
        document.querySelectorAll('.discovery-category').forEach(input => {
            input.checked = state.categories.has(input.dataset.category);
        });
    }

    async function savePrefs(panel) {
        const note = panel.querySelector('.discovery-dialog-note');
        try {
            const token = document.querySelector('meta[name="deezspotag-csrf-token"]')?.content;
            const headers = { 'Content-Type': 'application/json' };
            if (token) headers['X-CSRF-TOKEN'] = token;
            const currentResponse = await fetch('/api/settings', { cache: 'no-store' });
            if (!currentResponse.ok) throw new Error('Could not load current settings.');
            const current = await currentResponse.json();
            current.discoverySpotlightEnabled = document.getElementById('discoveryPrefEnabled')?.checked ?? true;
            current.discoverySpotlightAutoRotate = document.getElementById('discoveryPrefAutoRotate')?.checked ?? true;
            current.discoverySpotlightRotationSeconds = clampSeconds(Number(document.getElementById('discoveryPrefRotationSeconds')?.value || 15));
            current.discoverySpotlightCategories = [...document.querySelectorAll('.discovery-category:checked')].map(input => input.dataset.category);
            const saveResponse = await fetch('/api/settings', { method: 'POST', headers, body: JSON.stringify(current) });
            if (!saveResponse.ok) throw new Error('Could not save preferences.');

            state.enabled = current.discoverySpotlightEnabled;
            state.autoRotate = current.discoverySpotlightAutoRotate;
            state.rotationSeconds = current.discoverySpotlightRotationSeconds;
            state.categories = new Set(current.discoverySpotlightCategories);
            section.dataset.discoveryEnabled = String(state.enabled);
            section.dataset.discoveryAutorotate = String(state.autoRotate);
            section.dataset.discoveryRotationSeconds = String(state.rotationSeconds);
            section.dataset.discoveryCategories = [...state.categories].join(',');
            if (!state.enabled) {
                section.style.display = 'none';
                ambient.style.display = 'none';
                return true;
            }
            void loadCandidates({ preserve: true });
            return true;
        } catch (error) {
            if (note) note.textContent = `Could not save preferences: ${error.message}`;
            return false;
        }
    }

    if (prefsBtn && prefsTemplate) {
        prefsBtn.addEventListener('click', () => {
            if (dialogOpen || !globalThis.DeezSpoTag?.ui?.showModal) return;
            const panel = prefsTemplate.content.firstElementChild.cloneNode(true);
            dialogOpen = true;
            const modal = globalThis.DeezSpoTag.ui.showModal({
                title: 'Discovery Spotlight preferences',
                contentElement: panel,
                dialogClass: 'playlist-settings-modal discovery-settings-modal',
                buttons: [
                    { label: 'Cancel', value: false },
                    { label: 'Save', value: true, primary: true, onClick: () => savePrefs(panel) }
                ]
            });
            populatePrefsDialog();
            void modal.finally(() => { dialogOpen = false; });
        });
    }

    void loadCandidates();
    requestAnimationFrame(tick);
})();
