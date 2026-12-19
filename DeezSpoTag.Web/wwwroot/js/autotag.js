(() => {
    const DEFAULT_RENAME_SPOTIFY_ARTIST_FOLDERS = true;

    // Quality Checks is intentionally absent: it only inspects and flags, so it runs on its own
    // from its own section ("Run Selected Checks") and never joins a combined run.
    const ENHANCEMENT_RUN_SECTION_IDS = ["tag-gap-fill", "sidecars", "folder-uniformity"];

    // Conflicting sidecar toggles are mutually exclusive: at most one toggle of a pair
    // may be active. Enabling the other requires disabling the active one first.
    // Mirrors EnhancementWorkflowSelection.ExclusiveSidecarTogglePairs on the server.
    const SIDECAR_EXCLUSIVE_TOGGLE_PAIRS = [
        {
            firstId: "enhancementRemoveLineSyncedTtml",
            secondId: "enhancementRewriteLineSyncedTtml",
            firstLabel: "Remove line-synced TTML",
            secondLabel: "Rewrite line-synced TTML with word timing"
        },
        {
            firstId: "renameExistingAnimatedArtwork",
            secondId: "overwriteExistingAnimatedArtwork",
            firstLabel: "Rename existing animated artwork",
            secondLabel: "Overwrite existing animated artwork"
        }
    ];

    const DEFAULT_CONFIG = {
        creditControlsVersion: 1,
        platforms: ["deezer", "itunes"],
        path: null,
        customPath: null,
        playlistPath: null,
        tags: ["genre", "style", "bpm", "key", "releaseDate", "label"],
        downloadTags: ["genre", "bpm", "releaseDate", "label"],
        gapFillTags: ["genre", "style", "bpm", "key", "releaseDate", "label"],
        overwriteTags: [],
        separators: {
            id3: ", ",
            vorbis: null,
            mp4: ", "
        },
        id3v24: true,
        editionConflictReview: false,
        overwrite: false,
        threads: 16,
        strictness: 0.7,
        mergeGenres: true,
        mergeStyles: true,
        mergeMoods: false,
        camelot: false,
        parseFilename: false,
        shortTitle: false,
        downloadTagSource: "engine",
        matchDuration: false,
        maxDurationDifference: 30,
        matchById: false,
        multipleMatches: "Default",
        stylesOptions: "default",
        stylesCustomTag: { id3: "STYLE", vorbis: "STYLE", mp4: "STYLE" },
        moodCustomTag: { id3: "MOOD", vorbis: "MOOD", mp4: "MOOD" },
        trackNumberLeadingZeroes: 0,
        enableShazam: true,
        forceShazam: false,
        conflictResolution: null,
        skipTagged: false,
        includeSubfolders: true,
        multiplatform: false,
        titleRegex: null,
        manualReleasePreference: "album",
        manualForceFingerprint: true,
        moveSuccessLibraryFolderId: null,
        capitalizeGenres: false,
        id3CommLang: null,
        spotify: {
            clientId: null,
            clientSecret: null
        },
        // Fresh/reset settings only; saved profiles retain their own custom options.
        custom: { musicbrainz: { preferred_release_countries: "US" } },
        enhancement: {
            gapFilling: {
                folderIds: [],
                forceFingerprint: false
            },
            folderUniformity: {
                enabled: false,
                folderIds: [],
                enforceFolderStructure: true,
                moveMisplacedFiles: true,
                mergeIntoExistingDestinationFolders: true,
                renameFilesToTemplate: true,
                removeEmptyFolders: true,
                mergeNoAudioArtistFolders: true,
                reconcileOrphanArtistFolders: true,
                quarantineNoAudioDirectories: false,
                resolveSameTrackQualityConflicts: true,
                keepBothOnUnresolvedConflicts: true,
                onlyMoveWhenTagged: false,
                onlyReorganizeAlbumsWithFullTrackSets: false,
                skipCompilationFolders: false,
                skipVariousArtistsFolders: false,
                generateReconciliationReport: false,
                useShazamForUntaggedFiles: false,
                duplicateConflictPolicy: "keep_best",
                runDedupe: true,
                useShazamForDedupe: false,
                duplicatesFolderName: "%duplicates%",
                includeSubfolders: true
            },
            sidecars: {
                enabled: false,
                folderIds: [],
                queueLyricsRefresh: false,
                removeLineSyncedTtml: false,
                rewriteLineSyncedTtml: false
            },
            coverMaintenance: {
                enabled: false,
                folderIds: [],
                minResolution: 500,
                upgradeLowResolutionCovers: false,
                replaceMissingEmbeddedCovers: false,
                syncExternalCovers: false,
                queueAnimatedArtwork: false,
                renameExistingAnimatedArtwork: true,
                overwriteExistingAnimatedArtwork: false,
                removeOldAnimatedArtwork: false,
                useShazamForUntaggedFiles: false,
                workerCount: 8
            },
            qualityChecks: {
                enabled: false,
                folderIds: [],
                scope: "all",
                technicalProfiles: [],
                queueAtmosAlternatives: false,
                queueTechnicalProfileUpgrades: false,
                flagDuplicates: false,
                flagMissingTags: false,
                flagMismatchedMetadata: false,
                useDuplicatesFolder: true,
                useShazamForDedupe: false,
                duplicatesFolderName: "%duplicates%",
                cooldownMinutes: null
            }
        }
    };

    const TAGS = [
        { tag: "albumArt", label: "Album Art", tooltip: "Resolution is platform dependent" },
        { tag: "album", label: "Album" },
        { tag: "albumArtist", label: "Album Artist" },
        { tag: "artist", label: "Artist" },
        { tag: "artists", label: "Artists (multi)" },
        { tag: "title", label: "Title" },
        { tag: "version", label: "Version" },
        { tag: "remixer", label: "Remixers", tooltip: "Explicit remix credits from verified providers, including shared Shazam Song Details", sharedSongDetails: true },
        { tag: "genre", label: "Genre", tooltip: "Shared across enabled providers, including Last.fm, Spotify, Deezer, Discogs, Bandcamp, and Beatport." },
        { tag: "style", label: "Style / Subgenre", tooltip: "Shared across enabled providers, including classified Last.fm tags, Discogs, Bandcamp, and Beatport." },
        { tag: "label", label: "Label" },
        { tag: "releaseId", label: "Release ID" },
        { tag: "trackId", label: "Track ID" },
        { tag: "recordingId", label: "Recording ID" },
        { tag: "artistId", label: "Artist ID" },
        { tag: "albumArtistId", label: "Album Artist ID" },
        { tag: "releaseGroupId", label: "Release Group ID" },
        { tag: "albumId", label: "Album ID" },
        { tag: "releaseStatus", label: "Release Status" },
        { tag: "releaseCountry", label: "Release Country" },
        { tag: "barcode", label: "Barcode / UPC" },
        { tag: "media", label: "Media Format" },
        { tag: "source", label: "Source ID" },
        { tag: "bpm", label: "BPM", sharedSongDetails: true },
        { tag: "melodicness", label: "Melodicness", tooltip: "Shazam's algorithmic melodic-content analysis. Written as MELODICNESS.", sharedSongDetails: true },
        { tag: "acousticness", label: "Acousticness", tooltip: "Verified Shazam song analysis; respects the independent overwrite selection.", sharedSongDetails: true },
        { tag: "valence", label: "Valence", tooltip: "Verified Shazam song analysis; respects the independent overwrite selection.", sharedSongDetails: true },
        { tag: "danceability", label: "Danceability", tooltip: "Verified Shazam song analysis; respects the independent overwrite selection.", sharedSongDetails: true },
        { tag: "energy", label: "Energy", tooltip: "Verified Shazam song analysis; respects the independent overwrite selection.", sharedSongDetails: true },
        { tag: "key", label: "Key" },
        { tag: "mood", label: "Mood", tooltip: "Shared across enabled providers. Last.fm supplies controlled community mood tags." },
        { tag: "activity", label: "Activity", tooltip: "Activity tags such as workout, reading, and sleeping." },
        { tag: "catalogNumber", label: "Catalog Number" },
        { tag: "trackNumber", label: "Track Number" },
        { tag: "discNumber", label: "Disc Number" },
        { tag: "discTotal", label: "Disc Total" },
        { tag: "duration", label: "Duration" },
        { tag: "trackTotal", label: "Track Total" },
        { tag: "releaseType", label: "Release Type", tooltip: "Writes RELEASETYPE as album, single, EP, or compilation when identified by the metadata provider." },
        { tag: "isrc", label: "ISRC" },
        { tag: "publishDate", label: "Publish Date", tooltip: "Available from Beatport only" },
        { tag: "releaseDate", label: "Release Date" },
        { tag: "year", label: "Year", tooltip: "Alias of release date. Use Date Format = Y for year-only output." },
        { tag: "date", label: "Date (full)", tooltip: "Alias of release date. Use Date Format for final write format." },
        { tag: "explicit", label: "Explicit" },
        { tag: "copyright", label: "Copyright" },
        { tag: "composer", label: "Composer", sharedSongDetails: true },
        { tag: "lyricist", label: "Lyricist", sharedSongDetails: true },
        { tag: "involvedPeople", label: "Credits (producer, mixer, etc.)", sharedSongDetails: true },
        { tag: "songwriter", label: "Songwriter", tooltip: "Independent songwriter credit; never merged into Composer or Lyricist", sharedSongDetails: true },
        { tag: "producer", label: "Producers", sharedSongDetails: true },
        { tag: "executiveProducer", label: "Executive Producers", sharedSongDetails: true },
        { tag: "coProducer", label: "Co-Producers", sharedSongDetails: true },
        { tag: "additionalProducer", label: "Additional Producers", sharedSongDetails: true },
        { tag: "vocalProducer", label: "Vocal Producers", sharedSongDetails: true },
        { tag: "engineer", label: "Engineers", sharedSongDetails: true },
        { tag: "recordingEngineer", label: "Recording Engineers", sharedSongDetails: true },
        { tag: "mixingEngineer", label: "Mixing Engineers", sharedSongDetails: true },
        { tag: "masteringEngineer", label: "Mastering Engineers", sharedSongDetails: true },
        { tag: "assistantEngineer", label: "Assistant Engineers", sharedSongDetails: true },
        { tag: "arranger", label: "Arrangers", sharedSongDetails: true },
        { tag: "orchestrator", label: "Orchestrators", sharedSongDetails: true },
        { tag: "conductor", label: "Conductors", sharedSongDetails: true },
        { tag: "performer", label: "Performers (vocals & instruments)", sharedSongDetails: true },
        { tag: "djMixer", label: "DJ Mixer", sharedSongDetails: true },
        { tag: "director", label: "Directors", sharedSongDetails: true },
        { tag: "publisher", label: "Publisher", sharedSongDetails: true },
        { tag: "description", label: "Description / Comment" },
        { tag: "replayGain", label: "ReplayGain" },
        { tag: "artistCountry", label: "Artist Country" },
        { tag: "artistCity", label: "Artist City" },
        { tag: "artistRegion", label: "Artist Region" },
        { tag: "artistLanguage", label: "Artist Language" },
        { tag: "language", label: "Track Language" },
        { tag: "rating", label: "Rating" },
        { tag: "url", label: "URL" },
        { tag: "otherTags", label: "Other Tags", tooltip: "Specific tags only for some platforms (Beatport, Discogs)" },
        { tag: "metaTags", label: "OneTagger Tags", tooltip: "Adds 1T_TAGGEDDATE tag with timestamp" },
        { tag: "unsyncedLyrics", label: "Unsynced Lyrics" },
        { tag: "syncedLyrics", label: "Synced Lyrics" },
        { tag: "ttmlLyrics", label: "TTML Lyrics" }
    ];

    const DOWNLOAD_TAG_LABELS = {
        title: "Title",
        artist: "Artist",
        artists: "Artists (multi)",
        album: "Album",
        albumArtist: "Album Artist",
        trackNumber: "Track Number",
        trackTotal: "Track Total",
        releaseType: "Release Type",
        discNumber: "Disc Number",
        discTotal: "Disc Total",
        genre: "Genre",
        year: "Year",
        date: "Date (full)",
        releaseDate: "Release Date",
        explicit: "Explicit",
        isrc: "ISRC",
        length: "Length",
        barcode: "Barcode/UPC",
        bpm: "BPM",
        key: "Key",
        danceability: "Danceability",
        energy: "Energy",
        valence: "Valence",
        acousticness: "Acousticness",
        instrumentalness: "Instrumentalness",
        speechiness: "Speechiness",
        loudness: "Loudness",
        liveness: "Liveness",
        melodicness: "Melodicness",
        tempo: "Tempo (BPM)",
        timeSignature: "Time Signature",
        replayGain: "ReplayGain",
        label: "Label",
        lyrics: "Lyrics (unsynced)",
        syncedLyrics: "Synced Lyrics",
        ttmlLyrics: "TTML Lyrics",
        copyright: "Copyright",
        composer: "Composer",
        lyricist: "Lyricist",
        involvedPeople: "Credits (producer, mixer, etc.)",
        songwriter: "Songwriter",
        producer: "Producers",
        executiveProducer: "Executive Producers",
        coProducer: "Co-Producers",
        additionalProducer: "Additional Producers",
        vocalProducer: "Vocal Producers",
        engineer: "Engineers",
        recordingEngineer: "Recording Engineers",
        mixingEngineer: "Mixing Engineers",
        masteringEngineer: "Mastering Engineers",
        assistantEngineer: "Assistant Engineers",
        arranger: "Arrangers",
        orchestrator: "Orchestrators",
        conductor: "Conductors",
        performer: "Performers (vocals & instruments)",
        djMixer: "DJ Mixer",
        director: "Directors",
        publisher: "Publisher",
        description: "Description / Comment",
        cover: "Cover Art",
        source: "Source ID",
        url: "Source URL",
        trackId: "Track ID (source)",
        releaseId: "Release ID (source)",
        recordingId: "Recording ID",
        artistId: "Artist ID",
        albumArtistId: "Album Artist ID",
        releaseGroupId: "Release Group ID",
        albumId: "Album ID",
        releaseStatus: "Release Status",
        releaseCountry: "Release Country",
        media: "Media Format",
        rating: "Rating"
    };
    const OVERWRITE_TAG_KEYS = [
        "title",
        "artist",
        "artists",
        "albumArtist",
        "album",
        "albumArt",
        "cover",
        "version",
        "remixer",
        "genre",
        "style",
        "label",
        "releaseId",
        "trackId",
        "recordingId",
        "artistId",
        "albumArtistId",
        "releaseGroupId",
        "albumId",
        "releaseStatus",
        "releaseCountry",
        "barcode",
        "media",
        "bpm",
        "danceability",
        "energy",
        "valence",
        "acousticness",
        "instrumentalness",
        "speechiness",
        "loudness",
        "tempo",
        "timeSignature",
        "liveness",
        "melodicness",
        "key",
        "mood",
        "catalogNumber",
        "trackNumber",
        "discNumber",
        "duration",
        "length",
        "trackTotal",
        "releaseType",
        "discTotal",
        "isrc",
        "publishDate",
        "releaseDate",
        "year",
        "date",
        "explicit",
        "copyright",
        "composer",
        "lyricist",
        "involvedPeople",
        "songwriter",
        "producer",
        "executiveProducer",
        "coProducer",
        "additionalProducer",
        "vocalProducer",
        "engineer",
        "recordingEngineer",
        "mixingEngineer",
        "masteringEngineer",
        "assistantEngineer",
        "arranger",
        "orchestrator",
        "conductor",
        "performer",
        "djMixer",
        "director",
        "melodicness",
        "publisher",
        "description",
        "replayGain",
        "artistCountry",
        "artistCity",
        "artistRegion",
        "artistLanguage",
        "language",
        "rating",
        "url",
        "lyrics",
        "unsyncedLyrics",
        "syncedLyrics",
        "ttmlLyrics",
        "otherTags",
        "metaTags"
    ];
    const HIDDEN_SPOTIFY_AUDIO_FEATURE_TAGS = [
        "danceability",
        "energy",
        "valence",
        "acousticness",
        "instrumentalness",
        "speechiness",
        "loudness",
        "liveness",
        "tempo",
        "timeSignature"
    ];
    const HIDDEN_SPOTIFY_AUDIO_FEATURE_TAG_SET = new Set(
        HIDDEN_SPOTIFY_AUDIO_FEATURE_TAGS.map((tag) => String(tag).toLowerCase())
    );
    const DEFAULT_LYRICS_TYPE_SELECTION = "lyrics,syllable-lyrics,ttml-lyrics,unsynced-lyrics";
    // Rich-type lookup priority default; plain lyrics stay pinned last.
    const DEFAULT_LYRICS_TYPE_ORDER = "ttml-lyrics,syllable-lyrics,lyrics";
    const LYRICS_TYPE_ORDER_RICH = ["ttml-lyrics", "syllable-lyrics", "lyrics"];
    const LYRICS_TYPE_PLAIN = "unsynced-lyrics";
    const DEFAULT_ARTWORK_SOURCE_ORDER = Object.freeze(["apple", "deezer", "spotify"]);
    const DEFAULT_ARTIST_ARTWORK_SOURCE_ORDER = Object.freeze(["apple", "deezer", "spotify"]);
    const LYRICS_PROVIDER_REGISTRY = Object.freeze(
        JSON.parse(document.getElementById("lyricsProviderRegistry")?.textContent || "[]")
    );
    const DEFAULT_LYRICS_SOURCE_ORDER = Object.freeze(
        LYRICS_PROVIDER_REGISTRY.map((provider) => String(provider.id || "").trim().toLowerCase()).filter(Boolean)
    );
    const ARTWORK_SOURCE_ORDER = [...DEFAULT_ARTWORK_SOURCE_ORDER];
    const ARTIST_ARTWORK_SOURCE_ORDER = ["apple", "deezer", "spotify", "lastfm"];
    const LYRICS_SOURCE_ORDER = [...DEFAULT_LYRICS_SOURCE_ORDER];
    const SOURCE_LABELS = new Map([
        ["lastfm", "Last.fm"],
        ["shazam", "Shazam"],
        ...LYRICS_PROVIDER_REGISTRY.map((provider) => [provider.id, provider.label])
    ]);
    const PROVIDER_PLATFORM_IDS = Object.freeze(Object.assign({
        lastfm: Object.freeze(["lastfm"]),
        shazam: Object.freeze(["shazam"])
    }, Object.fromEntries(LYRICS_PROVIDER_REGISTRY.map((provider) => [
        provider.id,
        Object.freeze([provider.id, ...(provider.aliases || [])])
    ]))));
    const ARTWORK_CAPABILITY_KEYS = Object.freeze(["cover", "albumart", "artwork"]);
    const LYRICS_CAPABILITY_KEYS = Object.freeze([
        "lyrics",
        "syncedlyrics",
        "unsyncedlyrics",
        "ttmllyrics",
        "syllablelyrics",
        "timesyncedlyrics"
    ]);

    const LYRICS_TYPE_OPTIONS = [
        { value: "lyrics", label: "Synced lyrics (line-synced .lrc)" },
        { value: "syllable-lyrics", label: "Enhanced lyrics (word-synced .lrc)" },
        { value: "ttml-lyrics", label: "TTML lyrics" },
        { value: "unsynced-lyrics", label: "Unsynced lyrics" }
    ];
    const LYRICS_FORMAT_OPTIONS = [
        { value: "lrc", label: "Synced lyrics (.lrc)" },
        { value: "ttml", label: "TTML lyrics (.ttml)" }
    ];

    const LYRICS_TYPE_ALIASES = {
        "synced-lyrics": "lyrics",
        "time-synced-lyrics": "syllable-lyrics",
        "timesynced-lyrics": "syllable-lyrics",
        "time_synced_lyrics": "syllable-lyrics",
        "syllablelyrics": "syllable-lyrics",
        "ttml": "ttml-lyrics",
        "ttml-lyrics": "ttml-lyrics",
        "ttmllyrics": "ttml-lyrics",
        "ttml_lyrics": "ttml-lyrics",
        "unsynced-lyrics": "unsynced-lyrics",
        "unsyncedlyrics": "unsynced-lyrics",
        "unsynced": "unsynced-lyrics",
        "unsynchronized-lyrics": "unsynced-lyrics",
        "unsynchronised-lyrics": "unsynced-lyrics"
    };
    const LYRICS_SELECTION_TAG_KEYS = new Set([
        "lyrics",
        "syncedlyrics",
        "unsyncedlyrics",
        "ttmllyrics",
        "syllablelyrics",
        "timesyncedlyrics"
    ]);


    const AUTOTAG_SELECTED_PLATFORMS_KEY = "autotag-selected-platforms";
    const AUTOTAG_ACTIVE_PROFILE_KEY = "autotag-active-profile-id";
    const AUTOTAG_FOLDER_UNIFORMITY_JOB_KEY = "autotag-folder-uniformity-job-id";
    const AUTOTAG_FOLDER_UNIFORMITY_STATUS_SNAPSHOT_KEY = "autotag-folder-uniformity-status-snapshot";
    const AUTOTAG_FOLDER_UNIFORMITY_LAST_SCAN_KEY = "autotag-folder-uniformity-last-scan";
    const AUTOTAG_QUALITY_CHECKS_LIBRARY_KEY = "autotag-quality-checks-library";
    const AUTOTAG_LIBRARY_FOLDERS_API = "/api/library/folders";
    const PROFILE_AUTOSAVE_DEBOUNCE_MS = 900;
    const ENHANCEMENT_LAST_SCAN_BANNER_MS = 15000;
    const DEFAULT_RECENT_DOWNLOAD_WINDOW_HOURS = 0;
    const DEFAULT_RECENT_DOWNLOAD_WINDOW_DAYS = 0;
    const MIN_RECENT_DOWNLOAD_WINDOW_DAYS = 5;
    const DEFAULT_RECENT_DOWNLOAD_ENHANCEMENT_TIME = "05:00";
    const state = {
        config: structuredClone(DEFAULT_CONFIG),
        platforms: [],
        libraryFolders: [],
        profiles: [],
        profilesLoaded: false,
        activeProfileId: null,
        authReady: false,
        jobId: null,
        pollTimer: null,
        profileSaveTimer: null,
        profileSaveInFlight: false,
        profileSaveQueued: false,
        profileSaveDirty: false,
        autoTagDefaults: null,
        autoTagDefaultsLoaded: false,
        autoTagDefaultsDirty: false,
        spotifyStatus: { connected: false, expiresAt: null, redirectUri: null },
        platformAuth: {},
        lockedTabTarget: null,
        settingsCache: null,
        folderUniformityJobId: null,
        folderUniformityResumeInFlight: false,
        folderUniformityLastScanTimer: null,
        syncLyricsFallbackOrder: null,
        syncArtworkFallbackOrder: null,
        syncArtistArtworkFallbackOrder: null,
        technicalProfilesCatalog: [],
        technicalProfilesLoading: false
    };
    let draggedPlatformId = null;

    const el = (id) => document.getElementById(id);
    const FOLDER_PREVIEW_SAMPLES = Object.freeze({
        artist: "Artist Name",
        artists: "Artist Name",
        album: "Album Name",
        playlist: "Playlist Name",
        title: "Track Name",
        track: "Track Name",
        tracknumber: "01",
        discnumber: "1",
        year: "2026",
        date: "2026-02-08"
    });
    const platformIconPreloadState = new Map();

    function canonicalizeProviderKey(value) {
        const normalized = normalizePlatformId(value);
        if (!normalized) {
            return "";
        }

        for (const [provider, mappedIds] of Object.entries(PROVIDER_PLATFORM_IDS)) {
            if ((mappedIds || []).some((id) => normalizePlatformId(id) === normalized)) {
                return provider;
            }
        }

        return normalized;
    }

    function getSourceLabel(value) {
        const key = canonicalizeProviderKey(value);
        return SOURCE_LABELS.get(key) || value;
    }

    function getLyricsSourceLabel(value) {
        const key = canonicalizeProviderKey(value);
        if (key === "apple") {
            return "Apple";
        }
        return getSourceLabel(value);
    }

    function normalizeProviderOrder(value, allowedOrder) {
        const allowed = new Set((allowedOrder || []).map((item) => String(item).toLowerCase()));
        const tokens = Array.isArray(value)
            ? value
            : String(value || "").split(",");
        const normalized = [];
        const seen = new Set();

        tokens.forEach((token) => {
            const provider = canonicalizeProviderKey(token);
            if (!provider || !allowed.has(provider) || seen.has(provider)) {
                return;
            }
            seen.add(provider);
            normalized.push(provider);
        });

        if (normalized.length === 0) {
            return [...allowedOrder];
        }

        return normalized;
    }

    function normalizeCapabilityToken(value) {
        return String(value || "")
            .trim()
            .toLowerCase()
            .replaceAll(/[^a-z0-9]/g, "");
    }

    function getPlatformCapabilityTokenSet(platform) {
        const tokens = new Set();
        const supported = Array.isArray(platform?.supportedTags) ? platform.supportedTags : [];
        const download = Array.isArray(platform?.downloadTags) ? platform.downloadTags : [];

        [...supported, ...download].forEach((tag) => {
            const normalized = normalizeCapabilityToken(tag);
            if (normalized) {
                tokens.add(normalized);
            }
        });

        if (platform?.supportsLyrics === true) {
            tokens.add("lyrics");
        }

        return tokens;
    }

    function getPlatformSupportedCapabilityTokenSet(platform) {
        const tokens = new Set();
        const supported = Array.isArray(platform?.supportedTags) ? platform.supportedTags : [];

        supported.forEach((tag) => {
            const normalized = normalizeCapabilityToken(tag);
            if (normalized) {
                tokens.add(normalized);
            }
        });

        if (platform?.supportsLyrics === true) {
            tokens.add("lyrics");
        }

        return tokens;
    }

    function platformHasCapability(platform, capabilityType) {
        if (!platform) {
            return false;
        }

        const tokens = getPlatformCapabilityTokenSet(platform);
        const requiredKeys = capabilityType === "artwork" || capabilityType === "artistArtwork"
            ? ARTWORK_CAPABILITY_KEYS
            : LYRICS_CAPABILITY_KEYS;
        return requiredKeys.some((key) => tokens.has(key));
    }

    function getAvailableFallbackProviders(capabilityType, allowedOrder) {
        if (!Array.isArray(allowedOrder) || allowedOrder.length === 0) {
            return [];
        }

        if (capabilityType === "lyrics") {
            return [...allowedOrder];
        }

        if (!Array.isArray(state.platforms) || state.platforms.length === 0) {
            return [...allowedOrder];
        }

        const enabledPlatforms = new Set((state.config.platforms || []).map((id) => normalizePlatformId(id)));
        const platformById = new Map(
            state.platforms.map((platform) => [normalizePlatformId(platform?.id), platform])
        );

        const available = [];
        allowedOrder.forEach((provider) => {
            const providerKey = String(provider || "").toLowerCase();
            const mappedIds = PROVIDER_PLATFORM_IDS[providerKey] || [providerKey];

            const enabledMappedIds = mappedIds.filter((id) => enabledPlatforms.has(normalizePlatformId(id)));
            if (enabledMappedIds.length === 0) {
                return;
            }

            if (capabilityType === "artistArtwork" && providerKey === "lastfm") {
                available.push(providerKey);
                return;
            }

            const hasCapability = enabledMappedIds.some((id) => {
                const platform = platformById.get(normalizePlatformId(id));
                // If an enabled mapped platform id is unknown to metadata, keep provider visible.
                if (!platform) {
                    return true;
                }
                return platformHasCapability(platform, capabilityType);
            });

            if (hasCapability) {
                available.push(providerKey);
            }
        });

        return available;
    }

    function applyDefaultSourceAvailability(selectId, allowedOrder, availableOrder) {
        ensureDefaultSourceOptions(selectId, allowedOrder);
        const select = el(selectId);
        if (!(select instanceof HTMLSelectElement)) {
            return;
        }

        const availableSet = new Set((availableOrder || []).map((item) => String(item).toLowerCase()));
        const hasAvailabilityFilter = Array.isArray(state.platforms) && state.platforms.length > 0;
        Array.from(select.options).forEach((option) => {
            const optionValue = String(option.value || "").toLowerCase();
            const isAvailable = !hasAvailabilityFilter || availableSet.has(optionValue);
            option.disabled = !isAvailable;
            option.hidden = !isAvailable;
        });

        select.dataset.hasAvailableSources = (!hasAvailabilityFilter || availableSet.size > 0) ? "1" : "0";
        if (hasAvailabilityFilter && !availableSet.has(String(select.value || "").toLowerCase())) {
            const preferred = allowedOrder.find((provider) => availableSet.has(provider));
            if (preferred) {
                select.value = preferred;
            }
        }
    }

    function getPrimaryProvider(value, allowedOrder) {
        const normalized = normalizeProviderOrder(value, allowedOrder);
        if (normalized.length > 0) {
            return normalized[0];
        }
        return allowedOrder[0] || "";
    }

    function buildPreferredProviderOrder(primary, currentOrder, allowedOrder) {
        const normalizedCurrent = normalizeProviderOrder(currentOrder, allowedOrder);
        const normalizedPrimary = String(primary || "").trim().toLowerCase();
        const effectivePrimary = allowedOrder.includes(normalizedPrimary)
            ? normalizedPrimary
            : getPrimaryProvider(normalizedCurrent, allowedOrder);

        const merged = [effectivePrimary];
        normalizedCurrent.forEach((provider) => {
            if (!merged.includes(provider)) {
                merged.push(provider);
            }
        });
        allowedOrder.forEach((provider) => {
            if (!merged.includes(provider)) {
                merged.push(provider);
            }
        });

        return merged;
    }

    function resolveProviderForPlatform(platformId) {
        const normalizedId = normalizePlatformId(platformId);
        if (!normalizedId) {
            return null;
        }
        return canonicalizeProviderKey(normalizedId);
    }

    function ensureDefaultSourceOptions(selectId, allowedOrder) {
        const select = el(selectId);
        if (!(select instanceof HTMLSelectElement)) {
            return;
        }

        const current = canonicalizeProviderKey(select.value);
        select.innerHTML = "";
        (allowedOrder || []).forEach((provider) => {
            const option = document.createElement("option");
            option.value = provider;
            option.textContent = selectId === "lyricsDefaultSource"
                ? getLyricsSourceLabel(provider)
                : getSourceLabel(provider);
            select.appendChild(option);
        });

        if (current && (allowedOrder || []).includes(current)) {
            select.value = current;
        }
    }

    function rebuildSourceOrdersFromPlatforms() {
        const updateOrder = (target, next) => {
            target.splice(0, target.length, ...(Array.isArray(next) ? next : []));
        };

        const hasPlatformMetadata = Array.isArray(state.platforms) && state.platforms.length > 0;
        if (!hasPlatformMetadata) {
            updateOrder(ARTWORK_SOURCE_ORDER, DEFAULT_ARTWORK_SOURCE_ORDER);
            updateOrder(ARTIST_ARTWORK_SOURCE_ORDER, ["apple", "deezer", "spotify", "lastfm"]);
            updateOrder(LYRICS_SOURCE_ORDER, DEFAULT_LYRICS_SOURCE_ORDER);
            return;
        }

        const enabledPlatforms = new Set((state.config.platforms || []).map((id) => normalizePlatformId(id)));
        const artworkOrder = [];

        state.platforms.forEach((platform) => {
            const platformId = normalizePlatformId(platform?.id);
            if (!platformId || !enabledPlatforms.has(platformId)) {
                return;
            }

            const provider = resolveProviderForPlatform(platformId);
            if (!provider) {
                return;
            }

            if (platform?.name) {
                SOURCE_LABELS.set(provider, platform.name);
            }

            if (platformHasCapability(platform, "artwork") && !artworkOrder.includes(provider)) {
                artworkOrder.push(provider);
            }

        });

        updateOrder(
            ARTWORK_SOURCE_ORDER,
            artworkOrder.length > 0 ? artworkOrder : DEFAULT_ARTWORK_SOURCE_ORDER
        );
        updateOrder(ARTIST_ARTWORK_SOURCE_ORDER, ["apple", "deezer", "spotify", "lastfm"]);
        updateOrder(LYRICS_SOURCE_ORDER, DEFAULT_LYRICS_SOURCE_ORDER);
    }

    function syncDefaultSourceSelectFromOrder(selectId, orderValue, allowedOrder) {
        const select = el(selectId);
        if (!(select instanceof HTMLSelectElement)) {
            return;
        }

        const primary = getPrimaryProvider(orderValue, allowedOrder);
        if (primary && allowedOrder.includes(primary)) {
            select.value = primary;
        }
    }

    function resolveSavedFallbackOrder({ fallbackEnabled, defaultSourceId, fallbackOrderValue, allowedOrder }) {
        if (fallbackEnabled) {
            return normalizeProviderOrder(fallbackOrderValue, allowedOrder).join(",");
        }

        const defaultSource = defaultSourceId ? el(defaultSourceId)?.value : null;
        return buildPreferredProviderOrder(defaultSource, fallbackOrderValue, allowedOrder).join(",");
    }

    function preloadPlatformIcon(url) {
        if (!url || platformIconPreloadState.has(url)) {
            return;
        }

        platformIconPreloadState.set(url, "loading");
        const image = new Image();
        image.addEventListener("load", () => {
            platformIconPreloadState.set(url, "ready");
        }, { once: true });
        image.addEventListener("error", () => {
            platformIconPreloadState.set(url, "error");
        }, { once: true });
        image.src = url;
    }

    function preloadPlatformIcons(platforms) {
        if (!Array.isArray(platforms) || platforms.length === 0) {
            return;
        }

        platforms.forEach((platform) => {
            const primary = platform?.icon || "";
            const fallback = platform?.fallbackIcon || "";
            preloadPlatformIcon(primary);
            if (fallback && fallback !== primary) {
                preloadPlatformIcon(fallback);
            }
        });
    }

    function normalizeTagSelectionToken(tag) {
        const raw = String(tag || "").trim();
        if (!raw) {
            return "";
        }
        return normalizeCapabilityToken(normalizeTagSupportKey(raw));
    }

    function isLyricsSelectionTag(tag) {
        const token = normalizeTagSelectionToken(tag);
        return token ? LYRICS_SELECTION_TAG_KEYS.has(token) : false;
    }

    function removeLyricsSelectionTags(tags) {
        if (!Array.isArray(tags) || tags.length === 0) {
            return [];
        }
        return tags.filter((tag) => !isLyricsSelectionTag(tag));
    }

    function normalizeAutoTagSelectionKey(tag) {
        const raw = String(tag || "").trim();
        if (!raw) {
            return "";
        }
        const key = raw.toLowerCase();
        if (key === "cover") {
            return "albumArt";
        }
        if (key === "length") {
            return "duration";
        }
        if (key === "lyrics") {
            return "unsyncedLyrics";
        }
        return raw;
    }

    function normalizeAutoTagSelectionList(tags) {
        const result = [];
        const seen = new Set();
        (Array.isArray(tags) ? tags : []).forEach((tag) => {
            const normalized = normalizeAutoTagSelectionKey(tag);
            if (!normalized || isLyricsSelectionTag(normalized)) {
                return;
            }
            const key = normalized.toLowerCase();
            if (seen.has(key)) {
                return;
            }
            seen.add(key);
            result.push(normalized);
        });
        return result;
    }

    function getTagListForTarget(name) {
        if (name === "downloadTags") {
            return getDownloadTagsList();
        }
        if (name === "overwriteTags") {
            return getOverwriteTagsList();
        }
        if (name === "tags" || name === "gapFillTags") {
            return TAGS.filter((tag) => !isLyricsSelectionTag(tag.tag));
        }
        return TAGS;
    }

    function renderTags(containerId, selected, name) {
        const container = el(containerId);
        container.innerHTML = "";
        const list = getTagListForTarget(name);
        list.forEach((tag) => {
            const label = document.createElement("label");
            const input = document.createElement("input");
            input.type = "checkbox";
            input.dataset.tag = tag.tag;
            input.name = name;
            input.checked = selected.includes(tag.tag);
            const supported = isTagSelectionSupported(name, tag.tag);
            if (!supported) {
                input.disabled = true;
                label.classList.add("tag-disabled");
            }
            label.appendChild(input);
            label.appendChild(document.createTextNode(tag.label));
            if (tag.tooltip) {
                const tooltip = document.createElement("span");
                tooltip.className = "autotag-tooltip-icon";
                tooltip.title = tag.tooltip;
                tooltip.innerHTML = '<i class="fas fa-question-circle"></i>';
                label.appendChild(tooltip);
            }
            container.appendChild(label);
        });
    }

    function getDownloadTagSource() {
        const engineToggle = el("metadataSourceEngineEnabled");
        const deezerToggle = el("metadataSourceDeezerEnabled");
        const spotifyToggle = el("metadataSourceSpotifyEnabled");
        const configuredSource = normalizeDownloadTagSource(state.config.downloadTagSource);

        if (engineToggle?.checked === true && deezerToggle?.checked !== true && spotifyToggle?.checked !== true) {
            return "engine";
        }
        if (deezerToggle?.checked === true && spotifyToggle?.checked !== true) {
            return "deezer";
        }
        if (spotifyToggle?.checked === true && deezerToggle?.checked !== true) {
            return "spotify";
        }

        return configuredSource;
    }

    function setDownloadTagSource(source, options = {}) {
        const { syncUi = true } = options;
        const normalized = normalizeDownloadTagSource(source);
        state.config.downloadTagSource = normalized;

        if (!syncUi) {
            return;
        }

        const engineToggle = el("metadataSourceEngineEnabled");
        const deezerToggle = el("metadataSourceDeezerEnabled");
        const spotifyToggle = el("metadataSourceSpotifyEnabled");
        if (engineToggle) {
            engineToggle.checked = normalized === "engine";
        }
        if (deezerToggle) {
            deezerToggle.checked = normalized === "deezer";
        }
        if (spotifyToggle) {
            spotifyToggle.checked = normalized === "spotify";
        }

    }

    function enforceSingleDownloadSource(changedId) {
        const engineToggle = el("metadataSourceEngineEnabled");
        const deezerToggle = el("metadataSourceDeezerEnabled");
        const spotifyToggle = el("metadataSourceSpotifyEnabled");
        if (!engineToggle || !deezerToggle || !spotifyToggle) {
            setDownloadTagSource(state.config.downloadTagSource || "engine");
            return;
        }

        let nextSource = null;
        if (engineToggle.checked && !deezerToggle.checked && !spotifyToggle.checked) {
            nextSource = "engine";
        } else if (deezerToggle.checked && !engineToggle.checked && !spotifyToggle.checked) {
            nextSource = "deezer";
        } else if (spotifyToggle.checked && !engineToggle.checked && !deezerToggle.checked) {
            nextSource = "spotify";
        } else if (changedId === "metadataSourceEngineEnabled") {
            nextSource = "engine";
        } else if (changedId === "metadataSourceSpotifyEnabled") {
            nextSource = "spotify";
        } else if (changedId === "metadataSourceDeezerEnabled") {
            nextSource = "deezer";
        }

        if (!nextSource) {
            nextSource = normalizeDownloadTagSource(state.config.downloadTagSource || "engine");
        }

        setDownloadTagSource(nextSource);
    }

    function normalizeDownloadTagSource(downloadTagSource) {
        const normalized = String(downloadTagSource || "").trim().toLowerCase();
        if (normalized === "engine") {
            return "engine";
        }
        if (normalized === "spotify") {
            return "spotify";
        }
        return "deezer";
    }

    function getCurrentDownloadEngineId() {
        const normalized = String(state.settingsCache?.service || "").trim().toLowerCase();
        if (!normalized || normalized === "auto") {
            return "auto";
        }
        if (normalized === "apple" || normalized === "applemusic" || normalized === "itunes") {
            return "apple";
        }
        return normalized;
    }

    function getCurrentDownloadEngineLabel() {
        const engine = getCurrentDownloadEngineId();
        switch (engine) {
        case "amazon":
            return "Amazon Music";
        case "apple":
            return "Apple Music";
        case "auto":
            return "Auto";
        case "deezer":
            return "Deezer";
        case "qobuz":
            return "Qobuz";
        case "tidal":
            return "TIDAL";
        default:
            return engine ? engine.charAt(0).toUpperCase() + engine.slice(1) : "current download engine";
        }
    }

    function renderDownloadTagSourceContext() {
        const source = getDownloadTagSource();
        const helper = el("download-tag-source-helper");
        if (!helper) {
            return;
        }

        if (source === "engine") {
            helper.textContent = "Follow download engine: use the active download engine for metadata lookup while keeping the same Download tab tag selection.";
            return;
        }

        const sourceLabel = source === "spotify" ? "Spotify" : "Deezer";
        helper.textContent = `Uses ${sourceLabel} as the metadata source during download while keeping the same Download tab tag selection for every engine and output format.`;
    }

    function updateDownloadSourceAvailability() {
        const engineToggle = el("metadataSourceEngineEnabled");
        const deezerToggle = el("metadataSourceDeezerEnabled");
        const spotifyToggle = el("metadataSourceSpotifyEnabled");
        if (!(deezerToggle instanceof HTMLInputElement)
            || !(spotifyToggle instanceof HTMLInputElement)
            || !(engineToggle instanceof HTMLInputElement)) {
            return;
        }

        const spotifyUnavailable = state.authReady && state.spotifyStatus.connected !== true;
        spotifyToggle.title = spotifyUnavailable
            ? "Spotify login is not detected right now. You can still select Spotify, but some tags may be unavailable until connected."
            : "";
        engineToggle.disabled = false;
        deezerToggle.disabled = false;
    }

    function trimTrailingPathSeparators(value) {
        let end = value.length;
        while (end > 0) {
            const ch = value.codePointAt(end - 1);
            if (ch === 47 || ch === 92) {
                end -= 1;
                continue;
            }
            break;
        }

        return value.slice(0, end);
    }

    function normalizePathKey(path) {
        const normalized = String(path || "").trim().replaceAll("\\", "/");
        return trimTrailingPathSeparators(normalized).toLowerCase();
    }

    function isFolderEnabledFlag(value) {
        const normalized = String(value ?? "").trim().toLowerCase();
        if (!normalized) {
            return true;
        }
        if (typeof value === "boolean") {
            return value;
        }
        if (typeof value === "number") {
            return value !== 0;
        }
        return !/^(false|0|no|off|disabled)$/i.test(normalized);
    }

    function getSuccessLibraryById(id) {
        if (!Number.isFinite(id)) {
            return null;
        }
        return state.libraryFolders.find((folder) => folder.id === id && isMusicEnhancementEligibleFolder(folder)) || null;
    }

    function renderSuccessLibraryOptions() {
        const select = el("autotag-move-success-library");
        if (!select) {
            return;
        }

        select.innerHTML = "";
        const placeholder = document.createElement("option");
        placeholder.value = "";
        placeholder.textContent = "Select library folder";
        select.appendChild(placeholder);

        state.libraryFolders
            .filter(isMusicEnhancementEligibleFolder)
            .forEach((folder) => {
            const label = folder.displayName || folder.libraryName || folder.rootPath || "Unnamed library";
            const option = document.createElement("option");
            option.value = String(folder.id);
            option.textContent = label;
            select.appendChild(option);
            });
    }

    function resolveLibraryFolderContentMode(folder) {
        const normalized = String(folder?.desiredQuality ?? "").trim().toLowerCase();
        if (!normalized) {
            return "music";
        }
        if (normalized.includes("video")) {
            return "video";
        }
        if (normalized.includes("podcast")) {
            return "podcast";
        }
        if (normalized.includes("atmos") || normalized === "5") {
            return "atmos";
        }
        return "music";
    }

    function isMusicEnhancementEligibleFolder(folder) {
        if (!folder || !isFolderEnabledFlag(folder.enabled)) {
            return false;
        }

        const contentMode = resolveLibraryFolderContentMode(folder);
        return contentMode !== "video" && contentMode !== "podcast";
    }

    function updateFolderSelectionSummary(triggerId, hiddenInputId, selectedIds) {
        const trigger = el(triggerId);
        const hiddenInput = el(hiddenInputId);
        const normalizedIds = parseFolderIdList(selectedIds);
        if (hiddenInput) {
            hiddenInput.value = normalizedIds.join(",");
        }
        if (!trigger) {
            return;
        }

        if (normalizedIds.length === 0) {
            trigger.textContent = "All enabled music folders";
            return;
        }

        const selectedFolders = state.libraryFolders.filter((folder) => normalizedIds.includes(folder.id));
        if (selectedFolders.length === 1) {
            trigger.textContent = selectedFolders[0].displayName || selectedFolders[0].libraryName || selectedFolders[0].rootPath || "1 folder selected";
            return;
        }

        trigger.textContent = `${selectedFolders.length} folders selected`;
    }

    function updateCoverMaintenanceFolderSummary(selectedIds) {
        updateFolderSelectionSummary("enhancementCoverFolderTrigger", "enhancementCoverFolder", selectedIds);
    }

    function updateGapFillingFolderSummary(selectedIds) {
        updateFolderSelectionSummary("enhancementGapFillFolderTrigger", "enhancementGapFillFolder", selectedIds);
    }

    function updateFolderUniformityFolderSummary(selectedIds) {
        updateFolderSelectionSummary("enhancementFolderUniformityFolderTrigger", "enhancementFolderUniformityFolder", selectedIds);
    }

    function setupSimpleDropdown(dropdownId, triggerId, menuId) {
        const dropdown = el(dropdownId);
        const trigger = el(triggerId);
        const menu = el(menuId);
        if (!dropdown || !trigger || !menu || dropdown.dataset.bound === "true") {
            return;
        }

        dropdown.dataset.bound = "true";
        trigger.addEventListener("click", (event) => {
            event.preventDefault();
            event.stopPropagation();
            menu.classList.toggle("show");
        });

        document.addEventListener("click", (event) => {
            if (!dropdown.contains(event.target)) {
                menu.classList.remove("show");
            }
        });
    }

    function setupCoverMaintenanceFolderDropdown() {
        setupSimpleDropdown("enhancementCoverFolderDropdown", "enhancementCoverFolderTrigger", "enhancementCoverFolderMenu");
    }

    function setupGapFillingFolderDropdown() {
        setupSimpleDropdown("enhancementGapFillFolderDropdown", "enhancementGapFillFolderTrigger", "enhancementGapFillFolderMenu");
    }

    function setupFolderUniformityFolderDropdown() {
        setupSimpleDropdown("enhancementFolderUniformityFolderDropdown", "enhancementFolderUniformityFolderTrigger", "enhancementFolderUniformityFolderMenu");
    }

    function renderEnhancementFolderOptions() {
        ensureEnhancementDefaults();
        const gapFillOptions = el("enhancementGapFillFolderOptions");
        if (gapFillOptions) {
            const selectedIds = parseFolderIdList(state.config.enhancement.gapFilling.folderIds);
            gapFillOptions.innerHTML = "";
            state.libraryFolders
                .filter(isMusicEnhancementEligibleFolder)
                .forEach((folder) => {
                    const label = document.createElement("label");
                    label.className = "fallback-source-toggle";

                    const checkbox = document.createElement("input");
                    checkbox.type = "checkbox";
                    checkbox.dataset.gapFillFolderId = String(folder.id);
                    checkbox.checked = selectedIds.includes(folder.id);
                    checkbox.addEventListener("change", () => {
                        const ids = collectCheckedFolderIds(
                            gapFillOptions,
                            "input[data-gap-fill-folder-id]:checked",
                            "gapFillFolderId"
                        );
                        updateGapFillingFolderSummary(ids);
                    });

                    label.appendChild(checkbox);
                    label.append(` ${folder.displayName || folder.libraryName || folder.rootPath || "Unnamed library"}`);
                    gapFillOptions.appendChild(label);
                });

            updateGapFillingFolderSummary(selectedIds);
            setupGapFillingFolderDropdown();
        }

        const folderUniformityOptions = el("enhancementFolderUniformityFolderOptions");
        if (folderUniformityOptions) {
            const selectedIds = parseFolderIdList(state.config.enhancement.folderUniformity.folderIds);
            folderUniformityOptions.innerHTML = "";
            state.libraryFolders
                .filter(isMusicEnhancementEligibleFolder)
                .forEach((folder) => {
                    const label = document.createElement("label");
                    label.className = "fallback-source-toggle";

                    const checkbox = document.createElement("input");
                    checkbox.type = "checkbox";
                    checkbox.dataset.uniformityFolderId = String(folder.id);
                    checkbox.checked = selectedIds.includes(folder.id);
                    checkbox.addEventListener("change", () => {
                        const ids = collectCheckedFolderIds(
                            folderUniformityOptions,
                            "input[data-uniformity-folder-id]:checked",
                            "uniformityFolderId"
                        );
                        updateFolderUniformityFolderSummary(ids);
                    });

                    label.appendChild(checkbox);
                    label.append(` ${folder.displayName || folder.libraryName || folder.rootPath || "Unnamed library"}`);
                    folderUniformityOptions.appendChild(label);
                });

            updateFolderUniformityFolderSummary(selectedIds);
            setupFolderUniformityFolderDropdown();
        }

        const coverOptions = el("enhancementCoverFolderOptions");
        if (coverOptions) {
            const selectedIds = parseFolderIdList(state.config.enhancement.coverMaintenance.folderIds);
            coverOptions.innerHTML = "";
            state.libraryFolders
                .filter(isMusicEnhancementEligibleFolder)
                .forEach((folder) => {
                    const label = document.createElement("label");
                    label.className = "fallback-source-toggle";

                    const checkbox = document.createElement("input");
                    checkbox.type = "checkbox";
                    checkbox.dataset.folderId = String(folder.id);
                    checkbox.checked = selectedIds.includes(folder.id);
                    checkbox.addEventListener("change", () => {
                        const ids = collectCheckedFolderIds(
                            coverOptions,
                            "input[data-folder-id]:checked",
                            "folderId"
                        );
                        updateCoverMaintenanceFolderSummary(ids);
                    });

                    label.appendChild(checkbox);
                    label.append(` ${folder.displayName || folder.libraryName || folder.rootPath || "Unnamed library"}`);
                    coverOptions.appendChild(label);
                });

            updateCoverMaintenanceFolderSummary(selectedIds);
            setupCoverMaintenanceFolderDropdown();
        }

        refreshQualityChecksLibraryPicker();
        setupTechnicalProfilesDropdown();
        void refreshEnhancementTechnicalProfiles();
    }

    // The checks card picks ONE library, or "all libraries" to run them in turn. The choice is
    // never restored from the profile: every run starts with no library selected so the user
    // makes a fresh choice, and the picker is rebuilt from the current folder list.
    function refreshQualityChecksLibraryPicker() {
        const select = el("enhancementQualityLibrary");
        if (!select) {
            return;
        }

        const groups = new Map();
        state.libraryFolders
            .filter(isMusicEnhancementEligibleFolder)
            .forEach((folder) => {
                const key = qualityChecksLibraryKey(folder);
                if (!groups.has(key)) {
                    groups.set(key, {
                        value: key,
                        label: String(folder.libraryName || folder.displayName || folder.rootPath || `Library ${folder.id}`)
                    });
                }
            });

        select.innerHTML = "";
        const all = document.createElement("option");
        all.value = "";
        all.textContent = "All libraries";
        select.appendChild(all);
        [...groups.values()]
            .sort((left, right) => left.label.localeCompare(right.label, undefined, { sensitivity: "base" }))
            .forEach((group) => {
                const option = document.createElement("option");
                option.value = group.value;
                option.textContent = group.label;
                select.appendChild(option);
            });
        select.value = "";
        // Remember the last library the user picked and pre-select it next time (section 11 decision 2).
        // A stored key that no longer exists falls back to "all libraries".
        const storedKey = String(localStorage.getItem(AUTOTAG_QUALITY_CHECKS_LIBRARY_KEY) || "").trim();
        if (storedKey && groups.has(storedKey)) {
            select.value = storedKey;
        }

        if (select.dataset.qualityLibraryBound !== "true") {
            select.dataset.qualityLibraryBound = "true";
            select.addEventListener("change", () => {
                persistQualityChecksLibrary(select.value);
                void refreshEnhancementTechnicalProfiles();
                void refreshEnhancementAtmosDestinationPicker();
            });
        }
    }

    function persistQualityChecksLibrary(libraryKey) {
        const key = String(libraryKey || "").trim();
        if (key) {
            localStorage.setItem(AUTOTAG_QUALITY_CHECKS_LIBRARY_KEY, key);
        } else {
            localStorage.removeItem(AUTOTAG_QUALITY_CHECKS_LIBRARY_KEY);
        }
    }

    function qualityChecksLibraryKey(folder) {
        const libraryId = Number(folder?.libraryId);
        return Number.isFinite(libraryId) && libraryId > 0 ? `library:${libraryId}` : `folder:${folder?.id}`;
    }

    // The library scopes for a checks run, in a deterministic order. A library is one scope; a
    // folder that has no library row is its own single-folder scope. "all libraries" returns every
    // scope, and the caller runs them one at a time.
    function resolveQualityChecksLibraryScopes(folders, selectedLibraryKey) {
        const groups = new Map();
        folders
            .filter(isMusicEnhancementEligibleFolder)
            .forEach((folder) => {
                const key = qualityChecksLibraryKey(folder);
                if (!groups.has(key)) {
                    groups.set(key, {
                        key,
                        libraryName: String(folder.libraryName || folder.displayName || folder.rootPath || `Library ${folder.id}`),
                        folderIds: []
                    });
                }
                const folderId = Number(folder.id);
                if (Number.isFinite(folderId) && folderId > 0 && !groups.get(key).folderIds.includes(folderId)) {
                    groups.get(key).folderIds.push(folderId);
                }
            });

        let scopes = [...groups.values()].sort((left, right) =>
            left.libraryName.localeCompare(right.libraryName, undefined, { sensitivity: "base" }));
        if (selectedLibraryKey) {
            scopes = scopes.filter((scope) => scope.key === selectedLibraryKey);
        }

        return scopes.filter((scope) => scope.folderIds.length > 0);
    }

    function renderEnhancementTechnicalProfilesCatalog() {
        const container = el("enhancementTechnicalProfilesOptions");
        const status = el("enhancementTechnicalProfilesStatus");
        if (!container) {
            return;
        }

        const catalog = Array.isArray(state.technicalProfilesCatalog) ? state.technicalProfilesCatalog : [];
        const selectedProfiles = normalizeTechnicalProfiles(state.config?.enhancement?.qualityChecks?.technicalProfiles);
        const selectedSet = new Set(selectedProfiles.map((item) => item.toLowerCase()));

        container.innerHTML = "";
        if (state.technicalProfilesLoading) {
            const loading = document.createElement("div");
            loading.className = "helper";
            loading.textContent = "Loading technical profiles...";
            container.appendChild(loading);
            updateTechnicalProfilesSummary([]);
            return;
        }

        if (catalog.length === 0) {
            const empty = document.createElement("div");
            empty.className = "helper";
            empty.textContent = "No technical profiles found in the selected scope.";
            container.appendChild(empty);
            if (status) {
                status.textContent = "No profile data available for this folder/scope.";
            }
            state.config.enhancement.qualityChecks.technicalProfiles = [];
            updateTechnicalProfilesSummary([]);
            return;
        }

        const nextSelected = [];
        catalog.forEach((item) => {
            const profileValue = String(item?.value || "").trim();
            if (!profileValue) {
                return;
            }

            const row = document.createElement("label");
            row.className = "checkbox-group d-flex justify-content-between align-items-center";

            const input = document.createElement("input");
            input.type = "checkbox";
            input.dataset.technicalProfile = profileValue;
            input.checked = selectedSet.has(profileValue.toLowerCase());
            input.addEventListener("change", () => {
                syncSelectedTechnicalProfilesFromUI();
                scheduleProfileAutoSave();
            });

            const text = document.createElement("span");
            text.textContent = profileValue;
            text.className = "ms-2 flex-grow-1";

            const count = document.createElement("span");
            count.className = "helper";
            count.textContent = String(Number(item?.count || 0));

            row.appendChild(input);
            row.appendChild(text);
            row.appendChild(count);
            container.appendChild(row);

            if (input.checked) {
                nextSelected.push(profileValue);
            }
        });

        state.config.enhancement.qualityChecks.technicalProfiles = normalizeTechnicalProfiles(nextSelected);
        updateTechnicalProfilesSummary(nextSelected);
        if (status) {
            status.textContent = `${catalog.length} technical profile${catalog.length === 1 ? "" : "s"} available.`;
        }
    }

    function syncSelectedTechnicalProfilesFromUI() {
        const container = el("enhancementTechnicalProfilesOptions");
        if (!container) {
            return;
        }

        const selected = Array.from(container.querySelectorAll("input[data-technical-profile]:checked"))
            .map((input) => String(input.dataset.technicalProfile || "").trim());
        state.config.enhancement.qualityChecks.technicalProfiles = normalizeTechnicalProfiles(selected);
        updateTechnicalProfilesSummary(state.config.enhancement.qualityChecks.technicalProfiles);
    }

    function updateTechnicalProfilesSummary(selectedProfiles) {
        const trigger = el("enhancementTechnicalProfilesTrigger");
        if (!trigger) {
            return;
        }

        const normalized = normalizeTechnicalProfiles(selectedProfiles);
        if (normalized.length === 0) {
            trigger.textContent = "All profiles";
            return;
        }

        if (normalized.length === 1) {
            trigger.textContent = normalized[0];
            return;
        }

        trigger.textContent = `${normalized.length} profiles selected`;
    }

    function setupTechnicalProfilesDropdown() {
        setupSimpleDropdown("enhancementTechnicalProfilesDropdown", "enhancementTechnicalProfilesTrigger", "enhancementTechnicalProfilesMenu");
    }

    async function refreshEnhancementTechnicalProfiles() {
        const container = el("enhancementTechnicalProfilesOptions");
        if (!container) {
            return;
        }

        state.technicalProfilesLoading = true;
        renderEnhancementTechnicalProfilesCatalog();

        const librarySelect = el("enhancementQualityLibrary");
        const selectedLibraryKey = librarySelect ? String(librarySelect.value || "") : "";
        const folderIds = resolveQualityChecksLibraryScopes(state.libraryFolders, selectedLibraryKey)
            .flatMap((scope) => scope.folderIds);
        const scope = "all";

        const query = new URLSearchParams();
        query.set("scope", scope);
        if (folderIds.length > 0) {
            query.set("folderIds", folderIds.join(","));
        }

        try {
            const response = await fetch(`/api/autotag/enhancement/technical-profiles?${query.toString()}`);
            if (!response.ok) {
                throw new Error(`HTTP ${response.status}`);
            }

            const payload = await response.json().catch(() => null);
            const profiles = Array.isArray(payload?.profiles) ? payload.profiles : [];
            state.technicalProfilesCatalog = profiles
                .map((item) => ({
                    value: String(item?.value || "").trim(),
                    count: Number(item?.count || 0)
                }))
                .filter((item) => item.value.length > 0)
                .sort(compareTechnicalProfilesByQuality);
        } catch (error) {
            state.technicalProfilesCatalog = [];
            const status = el("enhancementTechnicalProfilesStatus");
            if (status) {
                status.textContent = `Failed to load technical profiles: ${error?.message || error}`;
            }
        } finally {
            state.technicalProfilesLoading = false;
            renderEnhancementTechnicalProfilesCatalog();
        }
    }

    async function loadEnrichmentLibraryFolders() {
        try {
            const response = await fetch(AUTOTAG_LIBRARY_FOLDERS_API);
            if (!response.ok) {
                throw new Error(`HTTP ${response.status}`);
            }

            const data = await response.json();
            const source = Array.isArray(data) ? data : [];
            const filtered = source
                .filter((item) => item?.rootPath)
                .filter((item) => isFolderEnabledFlag(item?.enabled))
                .map((item) => {
                    const id = Number.parseInt(String(item.id ?? ""), 10);
                    return {
                        id: Number.isFinite(id) ? id : 0,
                        enabled: isFolderEnabledFlag(item.enabled),
                        rootPath: String(item.rootPath || "").trim(),
                        displayName: String(item.displayName || item.libraryName || "").trim(),
                        libraryName: String(item.libraryName || "").trim(),
                        desiredQuality: String(item.desiredQuality || "").trim(),
                        autoTagProfileId: String(item.autoTagProfileId || "").trim() || null
                    };
                })
                .filter((item) => item.id > 0 && item.rootPath.length > 0);

            const dedup = new Map();
            filtered.forEach((item) => {
                const key = normalizePathKey(item.rootPath);
                if (!key || dedup.has(key)) {
                    return;
                }
                dedup.set(key, item);
            });

            state.libraryFolders = Array.from(dedup.values()).sort((a, b) => {
                const aName = (a.displayName || a.libraryName || a.rootPath).toLowerCase();
                const bName = (b.displayName || b.libraryName || b.rootPath).toLowerCase();
                if (aName < bName) {
                    return -1;
                }
                if (aName > bName) {
                    return 1;
                }
                return 0;
            });
        } catch (error) {
            console.warn("Failed to load library folders for enrichment destinations", error);
            state.libraryFolders = [];
        }

        renderSuccessLibraryOptions();
        renderEnhancementFolderOptions();
    }

    function ensureEffectivePlatforms(config) {
        if (!config || typeof config !== "object") {
            return config;
        }

        config.downloadTagSource = normalizeDownloadTagSource(config.downloadTagSource || getDownloadTagSource());
        const seen = new Set();
        let platforms = [];
        const sourceList = Array.isArray(config.platforms) ? config.platforms : [];

        sourceList.forEach((platform) => {
            const normalized = String(platform || "").trim();
            if (!normalized) {
                return;
            }
            const key = normalized.toLowerCase();
            if (seen.has(key)) {
                return;
            }
            seen.add(key);
            platforms.push(normalized);
        });

        if (state.authReady && !isPlatformAuthenticated("beatport")) {
            platforms = platforms.filter((platformId) => normalizePlatformId(platformId) !== "beatport");
        }

        config.platforms = platforms;
        config.multiplatform = platforms.length > 1;
        const shazamEnabled = platforms.some((platformId) => normalizePlatformId(platformId) === "shazam");
        config.enableShazam = shazamEnabled;
        if (!config.custom || typeof config.custom !== "object") {
            config.custom = {};
        }
        const shazamCustom = config.custom.shazam;
        if (shazamCustom && typeof shazamCustom === "object" && !Array.isArray(shazamCustom)) {
            if (typeof shazamCustom.force_match === "boolean") {
                config.forceShazam = shazamEnabled && shazamCustom.force_match;
            } else {
                config.forceShazam = shazamEnabled && Boolean(config.forceShazam);
            }
        } else {
            config.forceShazam = shazamEnabled && Boolean(config.forceShazam);
        }
        if (!shazamEnabled && String(config.conflictResolution || "").trim().toLowerCase() === "shazam") {
            config.conflictResolution = null;
        }
        return config;
    }

    function getDownloadTagsList() {
        return getDownloadTagIds()
            .map((tagId) => ({
            tag: tagId,
            label: DOWNLOAD_TAG_LABELS[tagId] || tagId
        }));
    }

    function getOverwriteTagsList() {
        const labels = new Map();
        TAGS.forEach((tag) => labels.set(tag.tag, tag.label));
        Object.entries(DOWNLOAD_TAG_LABELS).forEach(([tag, label]) => labels.set(tag, label));
        return OVERWRITE_TAG_KEYS
            .filter((tag) => !isLyricsSelectionTag(tag))
            .map((tag) => ({
                tag,
                label: labels.get(tag) || tag
            }));
    }

    function getDownloadTagIds() {
        const platformIds = getDownloadTagSourcePlatformIds();
        const allowedPlatformIds = new Set(platformIds.map((id) => String(id).toLowerCase()));
        const platformTags = state.platforms
            .filter((platform) => allowedPlatformIds.size === 0 || allowedPlatformIds.has(String(platform.id || "").toLowerCase()))
            .flatMap((platform) => Array.isArray(platform.downloadTags) ? platform.downloadTags : []);
        const tags = normalizeUniqueTagList(platformTags)
            .filter((tagId) => Object.hasOwn(DOWNLOAD_TAG_LABELS, tagId))
            .filter((tagId) => !isLyricsSelectionTag(tagId));
        if ((tags.includes("year") || tags.includes("date")) && !tags.includes("releaseDate")) {
            const dateIndex = tags.indexOf("date");
            tags.splice(tags.includes("date") ? dateIndex + 1 : tags.length, 0, "releaseDate");
        }
        if (tags.length > 0) {
            return tags;
        }

        return Object.keys(DOWNLOAD_TAG_LABELS).filter((tagId) => !isLyricsSelectionTag(tagId));
    }

    function getDownloadTagSourcePlatformIds() {
        const source = getDownloadTagSource();
        if (source === "deezer") {
            return ["deezer"];
        }
        if (source === "spotify") {
            return ["spotify"];
        }
        if (source === "apple" || source === "itunes") {
            return ["itunes", "applemusic", "apple"];
        }
        const active = Array.isArray(state.config.platforms) ? state.config.platforms : [];
        return active.length > 0 ? active : [];
    }

    function normalizeUniqueTagList(tags) {
        const result = [];
        const seen = new Set();
        (Array.isArray(tags) ? tags : []).forEach((raw) => {
            const tag = String(raw || "").trim();
            if (!tag) {
                return;
            }
            const key = tag.toLowerCase();
            if (seen.has(key)) {
                return;
            }
            seen.add(key);
            result.push(tag);
        });
        return result;
    }

    function normalizeDownloadTags(selected) {
        const selectedTags = removeLyricsSelectionTags(Array.isArray(selected) ? selected : []);
        const allowed = getDownloadTagIds();
        if (!allowed.length) {
            return selectedTags;
        }
        const allowedSet = new Set(allowed.map((tag) => String(tag).toLowerCase()));
        return selectedTags.filter((tag) => allowedSet.has(String(tag).toLowerCase()));
    }

    function syncEnhancementTagsWithEnrichment() {
        const enrichmentTags = normalizeAutoTagSelectionList(
            Array.isArray(state.config.tags) ? state.config.tags : []
        );
        const enhancementTags = normalizeAutoTagSelectionList(
            Array.isArray(state.config.gapFillTags) ? state.config.gapFillTags : []
        );
        const normalizedDownloadTags = normalizeDownloadTags(
            Array.isArray(state.config.downloadTags) ? state.config.downloadTags : []
        );
        const sharedTags = enrichmentTags.length > 0 ? enrichmentTags : enhancementTags;
        state.config.tags = sharedTags;
        state.config.downloadTags = normalizedDownloadTags;
        state.config.gapFillTags = sharedTags.slice();
        state.config.overwriteTags = normalizeOverwriteTags(
            Array.isArray(state.config.overwriteTags) ? state.config.overwriteTags : []
        );
    }

    function isDownloadTagSupported(tagKey) {
        const normalizedTag = String(tagKey || "").trim().toLowerCase();
        if (!normalizedTag) {
            return false;
        }
        return getDownloadTagIds().some((tag) => String(tag).toLowerCase() === normalizedTag);
    }

    function normalizeOverwriteTags(selected) {
        const selectedTags = removeLyricsSelectionTags(Array.isArray(selected) ? selected : []);
        const allowed = new Set(getOverwriteTagsList().map((tag) => String(tag.tag).toLowerCase()));
        return selectedTags.filter((tag) => allowed.has(String(tag).toLowerCase()));
    }

    function isTagSelectionSupported(name, tag) {
        if (name === "downloadTags") {
            return isDownloadTagSupported(tag);
        }
        if (name === "overwriteTags") {
            return isOverwriteTagSupported(tag);
        }
        return isTagSupported(tag);
    }

    function isOverwriteTagSupported(tag) {
        if (tag === "metaTags") {
            return true;
        }
        return isTagSupported(tag);
    }

    function refreshDownloadTagsForSource() {
        renderDownloadTagSourceContext();
        updateDownloadTagsVisibility();
        const downloadTagsContainer = el("autotag-download-tags");
        if (!getDownloadTagSource() || getDownloadTagIds().length === 0) {
            if (downloadTagsContainer) {
                downloadTagsContainer.innerHTML = "";
            }
            syncEnhancementTagsWithEnrichment();
            renderTags("gap-fill-tags", state.config.gapFillTags || [], "gapFillTags");
            return;
        }
        const selected = normalizeDownloadTags(state.config.downloadTags || []);
        state.config.downloadTags = selected;
        syncEnhancementTagsWithEnrichment();
        renderTags("autotag-download-tags", selected, "downloadTags");
        renderTags("gap-fill-tags", state.config.gapFillTags || [], "gapFillTags");
    }

    function updateDownloadTagsVisibility() {
        const source = getDownloadTagSource();
        const enabled = Boolean(source);
        const hasTagCatalog = enabled && getDownloadTagIds().length > 0;
        const helper = el("download-tags-helper");
        const grid = el("autotag-download-tags");
        const toggleButton = document.querySelector('button[data-tags-target="downloadTags"]');
        const toolbar = toggleButton?.closest(".tags-toolbar");
        if (toolbar) {
            toolbar.style.display = hasTagCatalog ? "flex" : "none";
        }
        if (grid) {
            grid.style.display = hasTagCatalog ? "grid" : "none";
        }
        if (helper) {
            helper.textContent = enabled
                ? `Select which tags to write during download. The selected tags apply across all download engines and supported output file formats; only metadata lookup source changes (${getDownloadTagSourceLabel(source)}).`
                : "Enable a metadata source to choose download tags.";
        }
    }

    function getDownloadTagSourceLabel(source) {
        if (source === "engine") {
            return `Download engine (${getCurrentDownloadEngineLabel()})`;
        }

        return source === "spotify" ? "Spotify" : "Deezer";
    }

    function ensureCustomDefaults() {
        if (!state.config.custom) {
            state.config.custom = {};
        }
        if (!state.config.custom.itunes) {
            state.config.custom.itunes = {};
        }
        // Per-option defaults are owned by the backend adapters and applied by
        // ensurePlatformCustomDefaults(). Do not duplicate a backend default here.
    }

    function ensurePlatformCustomDefaults() {
        if (!state.platforms.length) {
            return;
        }
        if (!state.config.custom) {
            state.config.custom = {};
        }
        state.platforms.forEach((platform) => {
            const options = platform.customOptions?.options || [];
            if (!options.length) {
                return;
            }
            if (!state.config.custom[platform.id]) {
                state.config.custom[platform.id] = {};
            }
            options.forEach((option) => {
                if (state.config.custom[platform.id][option.id] === undefined) {
                    state.config.custom[platform.id][option.id] = option.value?.value ?? null;
                }
            });
        });
    }

    function parseOptionalFolderId(value) {
        const parsed = Number.parseInt(String(value ?? "").trim(), 10);
        return Number.isFinite(parsed) && parsed > 0 ? parsed : null;
    }

    function collectCheckedFolderIds(container, selector, dataKey) {
        if (!container) {
            return [];
        }

        const values = Array.from(container.querySelectorAll(selector))
            .map((input) => parseOptionalFolderId(input?.dataset?.[dataKey]))
            .filter((item, index, array) => item != null && array.indexOf(item) === index);
        return values;
    }

    function parseFolderIdList(value) {
        const values = Array.isArray(value)
            ? value
            : String(value ?? "").split(",");
        return values
            .map((item) => parseOptionalFolderId(item))
            .filter((item, index, array) => item != null && array.indexOf(item) === index);
    }

    function normalizeTechnicalProfiles(value) {
        const source = Array.isArray(value) ? value : [];
        const seen = new Set();
        const normalized = [];
        source.forEach((item) => {
            const profile = String(item || "").trim();
            if (!profile) {
                return;
            }
            const key = profile.toLowerCase();
            if (seen.has(key)) {
                return;
            }
            seen.add(key);
            normalized.push(profile);
        });
        return normalized;
    }

    function getTechnicalProfileSortKey(profileValue) {
        const text = String(profileValue || "").trim();
        const parts = text.split("•").map((part) => part.trim());
        const extension = (parts[0] || "").replace(/^\./, "").toLowerCase();
        const bitsMatch = /(\d+)/.exec(parts[1] || "");
        const rateMatch = /([\d.]+)/.exec(parts[2] || "");

        const bitDepth = bitsMatch ? Number.parseInt(bitsMatch[1], 10) : 0;
        const sampleRateKhz = rateMatch ? Number.parseFloat(rateMatch[1]) : 0;

        const losslessExtensions = new Set(["flac", "alac", "wav", "aiff", "aif", "ape", "dsf", "dff"]);

        let formatRank = 1;
        if (text.toLowerCase().includes("atmos")) {
            formatRank = 4;
        } else if (losslessExtensions.has(extension)) {
            formatRank = bitDepth >= 24 || sampleRateKhz > 48 ? 3 : 2;
        }

        return { formatRank, bitDepth, sampleRateKhz, extension };
    }

    function compareTechnicalProfilesByQuality(a, b) {
        const aKey = getTechnicalProfileSortKey(a?.value);
        const bKey = getTechnicalProfileSortKey(b?.value);
        if (aKey.formatRank !== bKey.formatRank) {
            return aKey.formatRank - bKey.formatRank;
        }
        if (aKey.bitDepth !== bKey.bitDepth) {
            return aKey.bitDepth - bKey.bitDepth;
        }
        if (aKey.sampleRateKhz !== bKey.sampleRateKhz) {
            return aKey.sampleRateKhz - bKey.sampleRateKhz;
        }
        if (aKey.extension !== bKey.extension) {
            return aKey.extension.localeCompare(bKey.extension);
        }
        return String(a?.value || "").localeCompare(String(b?.value || ""));
    }

    function parseOptionalBoundedInt(value, min, max) {
        const text = String(value ?? "").trim();
        if (!text) {
            return null;
        }
        const parsed = Number.parseInt(text, 10);
        if (!Number.isFinite(parsed)) {
            return null;
        }
        return Math.max(min, Math.min(max, parsed));
    }

    function mapArtworkProviderToCoverSource(provider) {
        const normalized = String(provider || "").trim().toLowerCase();
        if (normalized === "apple") {
            return "itunes";
        }
        if (normalized === "deezer") {
            return "deezer";
        }
        return null;
    }

    function getCoverTargetResolutionPlatformProfiles() {
        if (!Array.isArray(state.platforms) || state.platforms.length === 0) {
            return [];
        }

        return state.platforms
            .map((platform) => {
                const options = platform?.customOptions?.options || [];
                const option = options.find((candidate) => candidate?.id === "art_resolution");
                if (!option) {
                    return null;
                }

                const min = Number.parseInt(String(option?.value?.min ?? 100), 10);
                const max = Number.parseInt(String(option?.value?.max ?? 5000), 10);
                const fallback = Number.parseInt(String(option?.value?.value ?? 1200), 10);

                return {
                    id: platform.id,
                    name: platform.name || platform.id,
                    min: Number.isFinite(min) ? min : 100,
                    max: Number.isFinite(max) ? max : 5000,
                    fallback: Number.isFinite(fallback) ? fallback : 1200
                };
            })
            .filter((profile) => profile != null);
    }

    function normalizeCoverTargetResolutionPlatform(platformId, profiles = null) {
        const availableProfiles = Array.isArray(profiles)
            ? profiles
            : getCoverTargetResolutionPlatformProfiles();
        const requested = String(platformId || "").trim();
        const requestedNormalized = normalizePlatformId(requested);

        if (availableProfiles.length === 0) {
            return requested || "deezer";
        }

        const matched = availableProfiles.find((profile) => normalizePlatformId(profile.id) === requestedNormalized);
        if (matched) {
            return matched.id;
        }

        const deezer = availableProfiles.find((profile) => normalizePlatformId(profile.id) === "deezer");
        if (deezer) {
            return deezer.id;
        }

        return availableProfiles[0].id;
    }

    function resolveCoverTargetResolutionPlatformFromProviderOrder(providerOrder, profiles) {
        const availableProfiles = Array.isArray(profiles) ? profiles : [];
        if (availableProfiles.length === 0) {
            return null;
        }

        const matchesPlatformId = (candidateId) => {
            const normalizedCandidate = normalizePlatformId(candidateId);
            return availableProfiles.find((profile) => normalizePlatformId(profile.id) === normalizedCandidate) || null;
        };

        const order = Array.isArray(providerOrder) ? providerOrder : [];
        for (const provider of order) {
            const providerKey = canonicalizeProviderKey(provider);
            const mappedIds = PROVIDER_PLATFORM_IDS[providerKey] || [providerKey];
            for (const mappedId of mappedIds) {
                const match = matchesPlatformId(mappedId);
                if (match) {
                    return match.id;
                }
            }
        }

        return normalizeCoverTargetResolutionPlatform("deezer", availableProfiles);
    }

    function resolveCoverMaintenanceTargetResolution(artworkSettings = null) {
        const settings = artworkSettings || readArtworkSettingsFromUI();
        const fallbackEnabled = settings.artworkFallbackEnabled ?? true;
        const providerOrder = fallbackEnabled
            ? normalizeProviderOrder(settings.artworkFallbackOrder || ARTWORK_SOURCE_ORDER.join(","), ARTWORK_SOURCE_ORDER)
            : buildPreferredProviderOrder(
                settings.artworkDefaultSource || el("artworkDefaultSource")?.value || ARTWORK_SOURCE_ORDER[0],
                settings.artworkFallbackOrder || ARTWORK_SOURCE_ORDER.join(","),
                ARTWORK_SOURCE_ORDER
            );
        const profiles = getCoverTargetResolutionPlatformProfiles();
        if (profiles.length > 0) {
            const platformId = resolveCoverTargetResolutionPlatformFromProviderOrder(providerOrder, profiles)
                || normalizeCoverTargetResolutionPlatform("deezer", profiles);
            const profile = profiles.find((candidate) => normalizePlatformId(candidate.id) === normalizePlatformId(platformId))
                || profiles[0];
            const configuredRaw = Number.parseInt(
                String(state.config?.custom?.[profile.id]?.art_resolution ?? profile.fallback),
                10
            );
            const configured = Number.isFinite(configuredRaw) ? configuredRaw : profile.fallback;
            const clampedToProfile = Math.max(profile.min, Math.min(profile.max, configured));
            const resolution = Math.max(300, Math.min(5000, clampedToProfile));
            return {
                mode: "platform",
                resolution,
                platformId: profile.id,
                platformName: profile.name
            };
        }

        return {
            mode: "manual",
            resolution: 1200,
            platformId: null,
            platformName: null
        };
    }

    function resolveCoverMaintenancePolicyFromTechnical(artworkSettings = null) {
        const settings = artworkSettings || readArtworkSettingsFromUI();
        const fallbackEnabled = settings.artworkFallbackEnabled ?? true;
        const providerOrder = fallbackEnabled
            ? normalizeProviderOrder(settings.artworkFallbackOrder || ARTWORK_SOURCE_ORDER.join(","), ARTWORK_SOURCE_ORDER)
            : buildPreferredProviderOrder(
                settings.artworkDefaultSource || el("artworkDefaultSource")?.value || ARTWORK_SOURCE_ORDER[0],
                settings.artworkFallbackOrder || ARTWORK_SOURCE_ORDER.join(","),
                ARTWORK_SOURCE_ORDER
            );

        const mappedSources = [];
        providerOrder.forEach((provider) => {
            const mapped = mapArtworkProviderToCoverSource(provider);
            if (mapped && !mappedSources.includes(mapped)) {
                mappedSources.push(mapped);
            }
        });

        return {
            providerOrder,
            sources: mappedSources,
            targetPolicy: resolveCoverMaintenanceTargetResolution(settings)
        };
    }

    function updateCoverMaintenanceTargetResolutionPolicyUI() {
        updateActiveProfileSummary();
    }

    function ensureEnhancementDefaults(config = state.config) {
        if (!config || typeof config !== "object") {
            return;
        }

        if (!config.enhancement || typeof config.enhancement !== "object") {
            config.enhancement = structuredClone(DEFAULT_CONFIG.enhancement);
            return;
        }

        const enhancement = config.enhancement;
        if (!enhancement.gapFilling || typeof enhancement.gapFilling !== "object") {
            enhancement.gapFilling = structuredClone(DEFAULT_CONFIG.enhancement.gapFilling);
        }
        if (!enhancement.folderUniformity || typeof enhancement.folderUniformity !== "object") {
            enhancement.folderUniformity = structuredClone(DEFAULT_CONFIG.enhancement.folderUniformity);
        }
        if (!enhancement.coverMaintenance || typeof enhancement.coverMaintenance !== "object") {
            enhancement.coverMaintenance = structuredClone(DEFAULT_CONFIG.enhancement.coverMaintenance);
        }
        if (!enhancement.sidecars || typeof enhancement.sidecars !== "object") {
            enhancement.sidecars = structuredClone(DEFAULT_CONFIG.enhancement.sidecars);
        }
        if (!enhancement.qualityChecks || typeof enhancement.qualityChecks !== "object") {
            enhancement.qualityChecks = structuredClone(DEFAULT_CONFIG.enhancement.qualityChecks);
        }

        const gapFilling = enhancement.gapFilling;
        gapFilling.folderIds = parseFolderIdList(gapFilling.folderIds);
        gapFilling.forceFingerprint = Boolean(gapFilling.forceFingerprint);
        delete gapFilling.folderId;

        const folderUniformity = enhancement.folderUniformity;
        const folderUniformityHasEnabledFlag = Object.hasOwn(folderUniformity, "enabled");
        folderUniformity.folderIds = parseFolderIdList(folderUniformity.folderIds);
        delete folderUniformity.folderId;
        folderUniformity.enforceFolderStructure = folderUniformity.enforceFolderStructure !== false;
        folderUniformity.moveMisplacedFiles = folderUniformity.moveMisplacedFiles !== false;
        folderUniformity.mergeIntoExistingDestinationFolders = folderUniformity.mergeIntoExistingDestinationFolders !== false;
        folderUniformity.renameFilesToTemplate = folderUniformity.renameFilesToTemplate !== false;
        folderUniformity.removeEmptyFolders = folderUniformity.removeEmptyFolders !== false;
        folderUniformity.mergeNoAudioArtistFolders = folderUniformity.mergeNoAudioArtistFolders !== false;
        folderUniformity.reconcileOrphanArtistFolders = folderUniformity.reconcileOrphanArtistFolders !== false;
        folderUniformity.quarantineNoAudioDirectories = folderUniformity.quarantineNoAudioDirectories === true;
        folderUniformity.resolveSameTrackQualityConflicts = folderUniformity.resolveSameTrackQualityConflicts !== false;
        folderUniformity.keepBothOnUnresolvedConflicts = folderUniformity.keepBothOnUnresolvedConflicts !== false;
        folderUniformity.onlyMoveWhenTagged = folderUniformity.onlyMoveWhenTagged === true;
        folderUniformity.onlyReorganizeAlbumsWithFullTrackSets = folderUniformity.onlyReorganizeAlbumsWithFullTrackSets === true;
        folderUniformity.skipCompilationFolders = folderUniformity.skipCompilationFolders === true;
        folderUniformity.skipVariousArtistsFolders = folderUniformity.skipVariousArtistsFolders === true;
        folderUniformity.generateReconciliationReport = folderUniformity.generateReconciliationReport === true;
        folderUniformity.useShazamForUntaggedFiles = folderUniformity.useShazamForUntaggedFiles === true;
        folderUniformity.duplicateConflictPolicy = String(folderUniformity.duplicateConflictPolicy || "keep_best").trim().toLowerCase() || "keep_best";
        folderUniformity.runDedupe = folderUniformity.runDedupe !== false;
        folderUniformity.useShazamForDedupe = folderUniformity.useShazamForDedupe === true;
        folderUniformity.includeSubfolders = folderUniformity.includeSubfolders !== false;
        folderUniformity.enabled = folderUniformityHasEnabledFlag
            ? folderUniformity.enabled === true
            : folderUniformity.enforceFolderStructure || folderUniformity.runDedupe;
        folderUniformity.duplicatesFolderName = String(
            folderUniformity.duplicatesFolderName || DEFAULT_CONFIG.enhancement.folderUniformity.duplicatesFolderName
        ).trim() || DEFAULT_CONFIG.enhancement.folderUniformity.duplicatesFolderName;
        delete folderUniformity.usePrimaryArtistFolders;
        delete folderUniformity.multiArtistSeparator;
        delete folderUniformity.createArtistFolder;
        delete folderUniformity.artistNameTemplate;
        delete folderUniformity.createAlbumFolder;
        delete folderUniformity.albumNameTemplate;
        delete folderUniformity.createCDFolder;
        delete folderUniformity.createStructurePlaylist;
        delete folderUniformity.createSingleFolder;
        delete folderUniformity.createPlaylistFolder;
        delete folderUniformity.playlistNameTemplate;
        delete folderUniformity.illegalCharacterReplacer;
        delete folderUniformity.preferredExtensions;
        delete folderUniformity.renameSpotifyArtistFolders;

        const coverMaintenance = enhancement.coverMaintenance;
        const coverMaintenanceHasEnabledFlag = Object.hasOwn(coverMaintenance, "enabled");
        coverMaintenance.folderIds = parseFolderIdList(coverMaintenance.folderIds);
        delete coverMaintenance.folderId;
        coverMaintenance.minResolution = Number.parseInt(String(coverMaintenance.minResolution ?? 500), 10);
        if (!Number.isFinite(coverMaintenance.minResolution)) {
            coverMaintenance.minResolution = 500;
        }
        coverMaintenance.minResolution = Math.max(100, Math.min(2000, coverMaintenance.minResolution));
        coverMaintenance.upgradeLowResolutionCovers = coverMaintenance.upgradeLowResolutionCovers === true;
        coverMaintenance.replaceMissingEmbeddedCovers = coverMaintenance.replaceMissingEmbeddedCovers === true;
        coverMaintenance.syncExternalCovers = coverMaintenance.syncExternalCovers === true;
        coverMaintenance.queueAnimatedArtwork = coverMaintenance.queueAnimatedArtwork === true;
        coverMaintenance.renameExistingAnimatedArtwork = coverMaintenance.renameExistingAnimatedArtwork !== false;
        coverMaintenance.overwriteExistingAnimatedArtwork = coverMaintenance.overwriteExistingAnimatedArtwork === true;
        coverMaintenance.removeOldAnimatedArtwork = coverMaintenance.removeOldAnimatedArtwork === true;
        coverMaintenance.useShazamForUntaggedFiles = coverMaintenance.useShazamForUntaggedFiles === true;
        coverMaintenance.enabled = coverMaintenanceHasEnabledFlag
            ? coverMaintenance.enabled === true
            : coverMaintenance.replaceMissingEmbeddedCovers
                || coverMaintenance.syncExternalCovers
                || coverMaintenance.upgradeLowResolutionCovers
                || coverMaintenance.queueAnimatedArtwork;
        coverMaintenance.workerCount = Number.parseInt(String(coverMaintenance.workerCount ?? 8), 10);
        if (!Number.isFinite(coverMaintenance.workerCount)) {
            coverMaintenance.workerCount = 8;
        }
        coverMaintenance.workerCount = Math.max(1, Math.min(32, coverMaintenance.workerCount));

        const qualityChecks = enhancement.qualityChecks;
        // Legacy flag: a stored qualityChecks.enabled value is honoured for profiles written by
        // older versions (the sidecars migration below still consults it), but it is never
        // synthesized or written any more — a checks run is identified by the "quality-checks"
        // feature on the job, not by this flag.
        if (Object.hasOwn(qualityChecks, "enabled")) {
            qualityChecks.enabled = qualityChecks.enabled === true;
        }
        qualityChecks.folderIds = parseFolderIdList(qualityChecks.folderIds);
        delete qualityChecks.folderId;
        qualityChecks.scope = String(qualityChecks.scope || "all").toLowerCase() === "watchlist" ? "watchlist" : "all";
        qualityChecks.technicalProfiles = normalizeTechnicalProfiles(qualityChecks.technicalProfiles);
        qualityChecks.queueAtmosAlternatives = qualityChecks.queueAtmosAlternatives === true;
        qualityChecks.queueTechnicalProfileUpgrades = qualityChecks.queueTechnicalProfileUpgrades === true;
        qualityChecks.flagDuplicates = qualityChecks.flagDuplicates === true;
        qualityChecks.flagMissingTags = qualityChecks.flagMissingTags === true;
        qualityChecks.flagMismatchedMetadata = qualityChecks.flagMismatchedMetadata === true;
        qualityChecks.useDuplicatesFolder = qualityChecks.useDuplicatesFolder !== false;
        qualityChecks.useShazamForDedupe = qualityChecks.useShazamForDedupe === true;
        qualityChecks.duplicatesFolderName = String(
            qualityChecks.duplicatesFolderName || DEFAULT_CONFIG.enhancement.qualityChecks.duplicatesFolderName
        ).trim() || DEFAULT_CONFIG.enhancement.qualityChecks.duplicatesFolderName;
        delete qualityChecks.minFormat;
        delete qualityChecks.minBitDepth;
        delete qualityChecks.minSampleRateKhz;
        qualityChecks.cooldownMinutes = parseOptionalBoundedInt(qualityChecks.cooldownMinutes, 0, 43200);

        const sidecars = enhancement.sidecars;
        const sidecarsHasEnabledFlag = Object.hasOwn(sidecars, "enabled");
        sidecars.folderIds = parseFolderIdList(sidecars.folderIds);
        if (sidecars.folderIds.length === 0) {
            sidecars.folderIds = parseFolderIdList(coverMaintenance.folderIds);
        }
        delete sidecars.folderId;
        if (sidecars.queueLyricsRefresh == null && Object.hasOwn(qualityChecks, "queueLyricsRefresh")) {
            sidecars.queueLyricsRefresh = qualityChecks.queueLyricsRefresh === true;
        }
        if (sidecars.removeLineSyncedTtml == null && Object.hasOwn(qualityChecks, "removeLineSyncedTtml")) {
            sidecars.removeLineSyncedTtml = qualityChecks.removeLineSyncedTtml === true;
        }
        if (sidecars.rewriteLineSyncedTtml == null && Object.hasOwn(qualityChecks, "rewriteLineSyncedTtml")) {
            sidecars.rewriteLineSyncedTtml = qualityChecks.rewriteLineSyncedTtml === true;
        }
        sidecars.queueLyricsRefresh = sidecars.queueLyricsRefresh === true;
        sidecars.removeLineSyncedTtml = sidecars.removeLineSyncedTtml === true;
        sidecars.rewriteLineSyncedTtml = sidecars.rewriteLineSyncedTtml === true;
        delete qualityChecks.queueLyricsRefresh;
        delete qualityChecks.removeLineSyncedTtml;
        delete qualityChecks.rewriteLineSyncedTtml;
        if (!sidecarsHasEnabledFlag) {
            const lyricsOn = sidecars.queueLyricsRefresh
                || sidecars.removeLineSyncedTtml
                || sidecars.rewriteLineSyncedTtml;
            sidecars.enabled = coverMaintenance.enabled === true
                || (qualityChecks.enabled === true && lyricsOn);
        } else {
            sidecars.enabled = sidecars.enabled === true;
        }
    }

    function createPlatformSpeedIcon(platform) {
        const speed = document.createElement("span");
        speed.className = "platform-meta-icon";
        speed.innerHTML = '<i class="fas fa-tachometer-alt"></i>';
        if (platform.maxThreads === 1) {
            speed.title = "This platform allows up to 1 concurrent search";
            return speed;
        }
        if (platform.maxThreads > 1) {
            speed.title = `This platform allows up to ${platform.maxThreads} concurrent searches`;
            return speed;
        }
        speed.title = "This platform allows unlimited concurrent searches";
        return speed;
    }

    function createPlatformMeta(platform) {
        const meta = document.createElement("div");
        meta.className = "platform-meta";
        meta.appendChild(createPlatformSpeedIcon(platform));

        if (platform.requiresAuth) {
            const lock = document.createElement("span");
            lock.className = "platform-meta-icon";
            lock.innerHTML = '<i class="fas fa-lock"></i>';
            lock.title = "Platform requires an account";
            meta.appendChild(lock);
        }

        if (platform.supportsLyrics) {
            const lyrics = document.createElement("span");
            lyrics.className = "platform-meta-icon";
            lyrics.innerHTML = '<i class="fas fa-microphone"></i>';
            lyrics.title = "Platform can fetch lyrics";
            meta.appendChild(lyrics);
        }

        return meta;
    }

    function createPlatformIcon(platform) {
        const isAppleMusic = normalizePlatformId(platform.id) === "applemusic";
        const primaryIcon = isAppleMusic
            ? globalThis.DeezSpoTag?.resolvePlatformIcon?.("applemusic", platform.fallbackIcon) || platform.fallbackIcon
            : platform.icon || platform.fallbackIcon || "";
        const fallbackIcon = platform.fallbackIcon || "";
        preloadPlatformIcon(primaryIcon);
        if (fallbackIcon && fallbackIcon !== primaryIcon) {
            preloadPlatformIcon(fallbackIcon);
        }

        const iconEl = document.createElement("img");
        iconEl.src = primaryIcon;
        if (isAppleMusic) {
            iconEl.dataset.platformIcon = "applemusic";
        }
        iconEl.alt = platform.name || platform.id;
        iconEl.className = "platform-icon";
        iconEl.loading = "eager";
        iconEl.decoding = "sync";
        if ("fetchPriority" in iconEl) {
            iconEl.fetchPriority = "high";
        }

        let usedFallbackIcon = false;
        iconEl.addEventListener("error", () => {
            if (!usedFallbackIcon && fallbackIcon && fallbackIcon !== primaryIcon) {
                usedFallbackIcon = true;
                iconEl.src = fallbackIcon;
                return;
            }
            iconEl.style.opacity = "0.45";
        });

        return iconEl;
    }

    function createPlatformCheckbox(platform, isSelected) {
        const checkbox = document.createElement("input");
        checkbox.type = "checkbox";
        checkbox.checked = isSelected;
        const selectable = isSelected || canEnablePlatform(platform);
        checkbox.disabled = !selectable;
        if (!selectable && platform.requiresAuth) {
            checkbox.title = state.authReady
                ? "Login required before enabling this platform."
                : "Checking login status...";
        }
        checkbox.addEventListener("change", () => togglePlatform(platform.id));
        return checkbox;
    }

    function createPlatformInfo(platform, isSelected) {
        const info = document.createElement("div");
        info.className = "platform-info";
        info.appendChild(createPlatformCheckbox(platform, isSelected));
        info.appendChild(createPlatformIcon(platform));

        const titleRow = document.createElement("div");
        titleRow.className = "platform-title";

        const name = document.createElement("span");
        name.textContent = platform.name;
        titleRow.appendChild(name);
        titleRow.appendChild(createPlatformMeta(platform));

        const text = document.createElement("div");
        text.className = "platform-text";
        text.appendChild(titleRow);
        if (platform.description) {
            const description = document.createElement("div");
            description.className = "platform-description";
            description.textContent = platform.description;
            text.appendChild(description);
        }
        if (platform.id === "beatport" && platform.requiresAuth && state.authReady && !isPlatformAuthenticated(platform.id)) {
            const authLink = document.createElement("a");
            authLink.className = "platform-auth-link";
            authLink.href = "/Login?tab=beatport-login";
            authLink.textContent = "Authenticate Beatport";
            text.appendChild(authLink);
        }

        info.appendChild(text);
        return info;
    }

    function createPlatformHandle(isSelected) {
        const handle = document.createElement("div");
        handle.className = "platform-handle";
        if (isSelected) {
            handle.classList.add("is-draggable");
            handle.setAttribute("draggable", "true");
        } else {
            handle.classList.add("is-disabled");
        }
        handle.innerHTML = `
            <svg class="platform-handle-icon" width="16" height="16" viewBox="0 0 16 16" aria-hidden="true" focusable="false">
                <rect x="2.5" y="3" width="11" height="1.6" rx="0.8"></rect>
                <rect x="2.5" y="7.2" width="11" height="1.6" rx="0.8"></rect>
                <rect x="2.5" y="11.4" width="11" height="1.6" rx="0.8"></rect>
            </svg>
        `;
        return handle;
    }

    function appendPlatformRow(container, platform) {
        const isSelected = state.config.platforms.includes(platform.id);
        const row = document.createElement("div");
        row.className = "platform-row";
        row.dataset.platformId = platform.id;
        if (isSelected) {
            row.classList.add("platform-row-draggable");
        }

        const handle = createPlatformHandle(isSelected);
        row.appendChild(createPlatformInfo(platform, isSelected));
        row.appendChild(handle);
        bindPlatformDrag(row, handle, platform.id, container);
        container.appendChild(row);
    }

    function renderPlatforms() {
        const container = el("autotag-platforms");
        container.innerHTML = "";
        rebuildSourceOrdersFromPlatforms();
        const order = state.config.platforms;
        const platforms = getPlatformsSortedBySelectionOrder(order);
        platforms.forEach((platform) => appendPlatformRow(container, platform));

        if (typeof state.syncLyricsFallbackOrder === "function") {
            state.syncLyricsFallbackOrder();
        }
        if (typeof state.syncArtworkFallbackOrder === "function") {
            state.syncArtworkFallbackOrder();
        }
        if (typeof state.syncArtistArtworkFallbackOrder === "function") {
            state.syncArtistArtworkFallbackOrder();
        }
        syncFallbackSourceControls();
        renderPlatformOptions();
    }

    function getPlatformsSortedBySelectionOrder(order) {
        return [...state.platforms].sort((a, b) => {
            const aIndex = order.indexOf(a.id);
            const bIndex = order.indexOf(b.id);
            const safeA = aIndex === -1 ? 999 : aIndex;
            const safeB = bIndex === -1 ? 999 : bIndex;
            return safeA - safeB;
        });
    }

    function bindPlatformDrag(row, handle, platformId, container) {
        if (handle.dataset.dragBound) {
            return;
        }

        handle.dataset.dragBound = "true";

        handle.addEventListener("dragstart", (event) => {
            if (!row.classList.contains("platform-row-draggable")) {
                event.preventDefault();
                return;
            }
            draggedPlatformId = platformId;
            event.dataTransfer.effectAllowed = "move";
            event.dataTransfer.setData("text/plain", platformId);
            row.classList.add("is-dragging");
        });

        handle.addEventListener("dragend", () => {
            draggedPlatformId = null;
            row.classList.remove("is-dragging");
            container.querySelectorAll(".platform-row").forEach((item) => item.classList.remove("is-drag-over"));
        });

        row.addEventListener("dragover", (event) => {
            if (!draggedPlatformId || draggedPlatformId === platformId || !row.classList.contains("platform-row-draggable")) {
                return;
            }
            event.preventDefault();
            row.classList.add("is-drag-over");
        });

        row.addEventListener("dragleave", () => {
            row.classList.remove("is-drag-over");
        });

        row.addEventListener("drop", (event) => {
            if (!draggedPlatformId || draggedPlatformId === platformId || !row.classList.contains("platform-row-draggable")) {
                return;
            }
            event.preventDefault();
            row.classList.remove("is-drag-over");
            reorderPlatform(draggedPlatformId, platformId);
        });
    }

    function togglePlatform(id) {
        const index = state.config.platforms.indexOf(id);
        if (index === -1) {
            const platform = state.platforms.find((item) => item.id === id);
            if (platform && !canEnablePlatform(platform)) {
                if (platform.requiresAuth) {
                    showToast(`${platform.name} requires successful login before it can be enabled.`, "warning");
                }
                renderPlatforms();
                return;
            }
            state.config.platforms.push(id);
        } else {
            state.config.platforms.splice(index, 1);
        }
        ensureEffectivePlatforms(state.config);
        storeSelectedPlatforms();
        renderPlatforms();
        syncEnhancementTagsWithEnrichment();
        renderTags("autotag-download-tags", state.config.downloadTags || [], "downloadTags");
        renderTags("autotag-tags", state.config.tags, "tags");
        renderTags("gap-fill-tags", state.config.gapFillTags || [], "gapFillTags");
        renderTags("autotag-overwrite-tags", state.config.overwriteTags, "overwriteTags");
    }

    function reorderPlatform(draggedId, targetId) {
        const order = state.config.platforms;
        const fromIndex = order.indexOf(draggedId);
        const toIndex = order.indexOf(targetId);
        if (fromIndex === -1 || toIndex === -1 || fromIndex === toIndex) {
            return;
        }
        order.splice(fromIndex, 1);
        order.splice(toIndex, 0, draggedId);
        renderPlatforms();
        storeSelectedPlatforms();
    }

    function ensurePlatformOptionDefaults(platformId, options) {
        if (!state.config.custom[platformId]) {
            state.config.custom[platformId] = {};
        }
        (options || []).forEach((option) => {
            const currentValue = state.config.custom[platformId][option.id];
            const unsetReleaseCountries = normalizePlatformId(platformId) === "musicbrainz"
                && option.id === "preferred_release_countries"
                && (currentValue == null || (typeof currentValue === "string" && currentValue.trim() === ""));
            if (currentValue === undefined || unsetReleaseCountries) {
                state.config.custom[platformId][option.id] = option.value?.value ?? null;
            }
        });
    }

    function normalizePlatformId(platformId) {
        return String(platformId || "").trim().toLowerCase();
    }

    // Order here is the two-column layout: the renderer alternates cards by index
    // (even -> left column, odd -> right), so this list decides which column each
    // card lands in. It is arranged so the two columns end at close to the same
    // height -- musicbrainz (17 options) and shazam (12) are the tall cards and are
    // kept in separate columns. See autotag.js renderPlatformOptions and
    // .autotag-platform-options in autotag.css.
    const TECHNICAL_PLATFORM_ORDER = Object.freeze([
        "lastfm",
        "discogs",
        "deezer",
        "beatport",
        "musicbrainz",
        "itunes",
        "musixmatch",
        "lrclib",
        "betterlyrics",
        "shazam",
        "audiomack",
        "soundcloud"
    ]);

    const TECHNICAL_PLATFORM_ORDER_INDEX = Object.freeze(
        TECHNICAL_PLATFORM_ORDER.reduce((acc, platformId, index) => {
            acc[platformId] = index;
            return acc;
        }, {})
    );
    const PLATFORM_OPTIONS_COLUMN_LAYOUT_QUERY = "(min-width: 993px)";

    function shouldUsePlatformOptionsColumnLayout() {
        if (typeof globalThis.matchMedia !== "function") {
            return true;
        }
        return globalThis.matchMedia(PLATFORM_OPTIONS_COLUMN_LAYOUT_QUERY).matches;
    }

    function createPlatformOptionLabel(option) {
        const label = document.createElement("label");
        label.textContent = option.label;
        if (option.tooltip) {
            label.title = option.tooltip;
        }
        return label;
    }

    function setPlatformOptionValue(platformId, optionId, value) {
        state.config.custom[platformId][optionId] = value;
        if (optionId === "art_resolution") {
            updateCoverMaintenanceTargetResolutionPolicyUI();
        }
    }

    function createBooleanPlatformOptionField(platform, option) {
        const field = document.createElement("div");
        field.className = "form-group";
        const wrapper = document.createElement("div");
        wrapper.className = "checkbox-group";
        const input = document.createElement("input");
        input.type = "checkbox";
        input.checked = Boolean(state.config.custom[platform.id][option.id]);
        input.addEventListener("change", () => {
            setPlatformOptionValue(platform.id, option.id, input.checked);
        });

        wrapper.appendChild(input);
        const text = document.createElement("span");
        text.textContent = option.label;
        if (option.tooltip) {
            text.title = option.tooltip;
        }
        wrapper.appendChild(text);
        field.appendChild(wrapper);
        return field;
    }

    function createNumberPlatformOptionField(platform, option) {
        const field = document.createElement("div");
        field.className = "form-group";
        field.appendChild(createPlatformOptionLabel(option));

        const min = option.value?.min ?? 0;
        const max = option.value?.max ?? 0;
        const step = option.value?.step ?? 1;
        const fallback = option.value?.value ?? 0;
        // Convert legacy Last.fm fractions before the renderer writes its initial value.
        // The unit travels with the custom profile so a new 1% cannot be read as legacy 100%.
        if (platform.id === "lastfm" && option.id === "minRelativeWeight") {
            const custom = state.config.custom[platform.id];
            const legacy = Number(custom[option.id]);
            if (String(custom.minRelativeWeightUnit || "").toLowerCase() !== "percent"
                && Number.isFinite(legacy) && legacy <= 1) {
                custom[option.id] = Math.max(0, legacy) * 100;
            }
            custom.minRelativeWeightUnit = "percent";
        }
        const rawValue = Number(state.config.custom[platform.id][option.id]);
        const initial = Number.isFinite(rawValue) ? rawValue : fallback;
        setPlatformOptionValue(platform.id, option.id, initial);

        if (option.value?.slider) {
            const row = document.createElement("div");
            row.className = "autotag-slider-row";

            const slider = document.createElement("input");
            slider.type = "range";
            slider.min = min;
            slider.max = max;
            slider.step = step;
            slider.value = initial;
            slider.className = "autotag-slider";

            const numberInput = document.createElement("input");
            numberInput.type = "number";
            numberInput.min = min;
            numberInput.max = max;
            numberInput.step = step;
            numberInput.value = initial;
            numberInput.className = "autotag-slider-number";

            const update = (nextRaw) => {
                const parsed = Number(nextRaw);
                if (!Number.isFinite(parsed)) {
                    return;
                }
                const clamped = Math.min(max, Math.max(min, parsed));
                slider.value = clamped;
                numberInput.value = clamped;
                setPlatformOptionValue(platform.id, option.id, clamped);
            };

            slider.addEventListener("input", () => update(slider.value));
            numberInput.addEventListener("input", () => update(numberInput.value));

            row.appendChild(slider);
            row.appendChild(numberInput);
            field.appendChild(row);
            return field;
        }

        const input = document.createElement("input");
        input.type = "number";
        input.min = min;
        input.max = max;
        input.step = step;
        input.value = initial;
        if (platform.normalizedId === "itunes" && option.id === "art_resolution") {
            input.id = "autotag-itunes-art-resolution";
        }
        input.addEventListener("input", () => {
            const parsed = Number.parseFloat(input.value);
            setPlatformOptionValue(platform.id, option.id, Number.isNaN(parsed) ? fallback : parsed);
        });
        field.appendChild(input);
        return field;
    }

    function createSelectPlatformOptionField(platform, option) {
        const field = document.createElement("div");
        field.className = "form-group";
        field.appendChild(createPlatformOptionLabel(option));
        const input = document.createElement("select");
        (option.value?.values || []).forEach((value) => {
            const opt = document.createElement("option");
            opt.value = value;
            opt.textContent = value;
            input.appendChild(opt);
        });
        input.value = state.config.custom[platform.id][option.id];
        input.addEventListener("change", () => {
            setPlatformOptionValue(platform.id, option.id, input.value);
        });
        field.appendChild(input);
        return field;
    }

    function createTextPlatformOptionField(platform, option) {
        const field = document.createElement("div");
        field.className = "form-group";
        field.appendChild(createPlatformOptionLabel(option));
        const input = document.createElement("input");
        input.type = option.value?.hidden ? "password" : "text";
        input.value = state.config.custom[platform.id][option.id] ?? "";
        input.addEventListener("input", () => {
            setPlatformOptionValue(platform.id, option.id, input.value);
        });
        field.appendChild(input);
        return field;
    }

    function createPlatformOptionField(platform, option) {
        const optionType = option.value?.type;
        if (optionType === "boolean") {
            return createBooleanPlatformOptionField(platform, option);
        }
        if (optionType === "number") {
            return createNumberPlatformOptionField(platform, option);
        }
        if (optionType === "option") {
            return createSelectPlatformOptionField(platform, option);
        }
        return createTextPlatformOptionField(platform, option);
    }

    function renderPlatformOptions() {
        const container = el("autotag-platform-options");
        if (!container) {
            return;
        }
        container.innerHTML = "";

        const selected = new Set((state.config.platforms || []).map((id) => normalizePlatformId(id)));
        const platformsForConfig = state.platforms
            .map((platform) => ({
                id: platform.id,
                normalizedId: normalizePlatformId(platform.id),
                name: platform.name,
                description: platform.description || "",
                icon: platform.icon || "",
                fallbackIcon: platform.fallbackIcon || "",
                options: platform.customOptions?.options || []
            }))
            .filter((platform) => platform.options.length > 0)
            .sort((a, b) => {
                const aOrder = TECHNICAL_PLATFORM_ORDER_INDEX[a.normalizedId];
                const bOrder = TECHNICAL_PLATFORM_ORDER_INDEX[b.normalizedId];
                const aRank = Number.isFinite(aOrder) ? aOrder : Number.MAX_SAFE_INTEGER;
                const bRank = Number.isFinite(bOrder) ? bOrder : Number.MAX_SAFE_INTEGER;
                if (aRank !== bRank) {
                    return aRank - bRank;
                }
                return a.name.localeCompare(b.name, undefined, { sensitivity: "base" });
            });

        if (platformsForConfig.length === 0) {
            const empty = document.createElement("div");
            empty.className = "helper";
            empty.textContent = "No platform-specific preferences are exposed by the current platform adapters.";
            container.appendChild(empty);
            return;
        }

        const useColumnLayout = shouldUsePlatformOptionsColumnLayout();
        state.platformOptionsColumnLayout = useColumnLayout;
        container.classList.toggle("is-column-layout", useColumnLayout);
        const optionColumns = useColumnLayout
            ? [0, 1].map(() => {
                const column = document.createElement("div");
                column.className = "autotag-platform-option-column";
                container.appendChild(column);
                return column;
            })
            : null;

        platformsForConfig.forEach((platform, index) => {
            ensurePlatformOptionDefaults(platform.id, platform.options);
            const isEnabled = selected.has(platform.normalizedId);
            const targetContainer = optionColumns ? optionColumns[index % optionColumns.length] : container;

            const section = document.createElement("section");
            section.className = "autotag-platform-option-block";
            section.dataset.platformId = platform.id;
            section.classList.toggle("is-enabled", isEnabled);
            section.classList.toggle("is-disabled", !isEnabled);

            const header = document.createElement("div");
            header.className = "autotag-platform-option-header";

            const headerMain = document.createElement("div");
            headerMain.className = "autotag-platform-option-header-main";

            const iconEl = document.createElement("img");
            iconEl.className = "autotag-platform-option-icon";
            iconEl.alt = `${platform.name} icon`;
            const isAppleMusic = platform.normalizedId === "applemusic";
            const primaryIcon = isAppleMusic
                ? globalThis.DeezSpoTag?.resolvePlatformIcon?.("applemusic", platform.fallbackIcon) || platform.fallbackIcon
                : platform.icon || platform.fallbackIcon || "";
            if (isAppleMusic) {
                iconEl.dataset.platformIcon = "applemusic";
            }
            const fallbackIcon = platform.fallbackIcon || "";
            if (primaryIcon) {
                iconEl.src = primaryIcon;
                let usedFallbackIcon = false;
                iconEl.addEventListener("error", () => {
                    if (!usedFallbackIcon && fallbackIcon && fallbackIcon !== primaryIcon) {
                        usedFallbackIcon = true;
                        iconEl.src = fallbackIcon;
                        return;
                    }
                    iconEl.style.opacity = "0.45";
                });
            } else {
                iconEl.style.opacity = "0.35";
            }
            headerMain.appendChild(iconEl);

            const titleWrap = document.createElement("div");
            titleWrap.className = "autotag-platform-option-title-wrap";
            const heading = document.createElement("h6");
            heading.textContent = platform.name;
            const tooltipLines = [];
            if (platform.description) {
                tooltipLines.push(platform.description);
            }
            if (platform.normalizedId === "itunes") {
                tooltipLines.push("Uses iTunes metadata/artwork. Lyrics require an active Apple Music subscription.");
            }
            if (tooltipLines.length > 0) {
                const tooltip = document.createElement("span");
                tooltip.className = "autotag-tooltip-icon ms-1";
                tooltip.title = tooltipLines.join("\n");
                tooltip.setAttribute("aria-label", tooltipLines.join(" "));
                tooltip.innerHTML = '<i class="fas fa-question-circle"></i>';
                heading.appendChild(tooltip);
            }
            titleWrap.appendChild(heading);

            headerMain.appendChild(titleWrap);
            header.appendChild(headerMain);

            const badges = document.createElement("div");
            badges.className = "autotag-platform-badges";

            const enabledBadge = document.createElement("span");
            enabledBadge.className = `autotag-platform-badge ${isEnabled ? "is-enabled" : "is-disabled"}`;
            enabledBadge.textContent = isEnabled ? "Enabled" : "Disabled";
            badges.appendChild(enabledBadge);

            header.appendChild(badges);
            section.appendChild(header);

            const optionsLabel = document.createElement("div");
            optionsLabel.className = "autotag-platform-option-label";
            optionsLabel.textContent = "Settings";
            section.appendChild(optionsLabel);

            const optionsFields = document.createElement("div");
            optionsFields.className = "autotag-platform-option-fields";

            if (platform.normalizedId === "shazam") {
                const conflictField = document.createElement("div");
                conflictField.className = "form-group";

                const conflictWrapper = document.createElement("div");
                conflictWrapper.className = "checkbox-group";

                const conflictInput = document.createElement("input");
                conflictInput.type = "checkbox";
                conflictInput.id = "conflictShazamGate";
                conflictInput.value = "shazam";
                conflictInput.checked = String(state.config.conflictResolution || "").trim().toLowerCase() === "shazam";
                conflictInput.addEventListener("change", () => {
                    state.config.conflictResolution = conflictInput.checked ? "shazam" : null;
                });

                const conflictLabel = document.createElement("span");
                conflictLabel.textContent = "Use Shazam for conflicting metadata";
                conflictWrapper.appendChild(conflictInput);
                conflictWrapper.appendChild(conflictLabel);
                const conflictTooltip = document.createElement("span");
                conflictTooltip.className = "autotag-tooltip-icon";
                conflictTooltip.title = "If Shazam cannot recognize a file, original metadata is retained and the file is marked failed/conflict.";
                conflictTooltip.setAttribute("aria-label", conflictTooltip.title);
                conflictTooltip.innerHTML = '<i class="fas fa-question-circle"></i>';
                conflictWrapper.appendChild(conflictTooltip);
                conflictField.appendChild(conflictWrapper);
                optionsFields.appendChild(conflictField);
            }

            platform.options.forEach((option) => {
                optionsFields.appendChild(createPlatformOptionField(platform, option));
            });

            if (optionsFields.children.length === 0) {
                const noOptions = document.createElement("div");
                noOptions.className = "autotag-platform-no-options";
                noOptions.textContent = "No settings are exposed for this platform.";
                section.appendChild(noOptions);
                targetContainer.appendChild(section);
                return;
            }

            section.appendChild(optionsFields);
            targetContainer.appendChild(section);
        });
        updateCoverMaintenanceTargetResolutionPolicyUI();
    }

    function refreshPlatformOptionsLayout() {
        const container = el("autotag-platform-options");
        if (!container) {
            return;
        }
        const useColumnLayout = shouldUsePlatformOptionsColumnLayout();
        if (state.platformOptionsColumnLayout === useColumnLayout) {
            return;
        }
        renderPlatformOptions();
    }

    // The vocabulary panel is the home of the profile run settings. It starts
    // expanded while Genre Intelligence is off, so the settings are discoverable;
    // an enabled profile collapses it to keep the vocabulary table in view.
    function syncVocabularyDisclosureToGenreEnablement() {
        const details = document.getElementById("pgTaxonDetails");
        if (!details) {
            return;
        }
        details.open = state.config?.genreIntelligence?.enabled !== true;
    }

    function loadConfigToUI() {
        ensureCustomDefaults();
        ensurePlatformCustomDefaults();
        ensureEnhancementDefaults();
        renderSuccessLibraryOptions();
        renderEnhancementFolderOptions();
        renderPlatforms();
        setDownloadTagSource(state.config.downloadTagSource || "engine");
        syncEnhancementTagsWithEnrichment();
        renderTags("autotag-tags", state.config.tags || [], "tags");
        refreshDownloadTagsForSource();
        renderTags("autotag-overwrite-tags", state.config.overwriteTags, "overwriteTags");
        updateDownloadSourceAvailability();
        renderFolderStructurePreview();

        const setChecked = (id, value) => {
            const field = el(id);
            if (field) {
                field.checked = value;
            }
        };
        const setValue = (id, value) => {
            const field = el(id);
            if (field) {
                field.value = value ?? "";
            }
        };

        const genreIntelligence = state.config.genreIntelligence || {};
        // The retired genre limit has no profile runtime control any more, so
        // there is no field to restore it into. Old profiles keep their value.
        setChecked("autotagGenreIntelligenceEnabled", genreIntelligence.enabled === true);
        setChecked("autotagGenreIntelligenceProviderFallback", genreIntelligence.preserveUnmappedTags !== false);
        setChecked("autotagGenreIntelligenceIncludeParents", genreIntelligence.includeParentGenres === true);
        setChecked("autotagGenreIntelligenceWriteContext", genreIntelligence.writeContext === true);
        setChecked("autotagGenreIntelligenceWriteMood", genreIntelligence.writeMood !== false);
        setChecked("autotagGenreIntelligenceWriteScene", genreIntelligence.writeScene === true);
        setChecked("autotag-overwrite", state.config.overwrite);
        setChecked("autotag-id3v24", state.config.id3v24);
        setChecked("autotag-edition-conflict-review", state.config.editionConflictReview);
        setChecked("autotag-short-title", state.config.shortTitle);
        setChecked("autotag-merge-genres", state.config.mergeGenres);
        setChecked("autotag-merge-styles", state.config.mergeStyles ?? state.config.mergeGenres);
        setChecked("autotag-merge-moods", state.config.mergeMoods ?? false);
        setChecked("autotag-camelot", state.config.camelot);
        if (el("autotag-multiplatform")) {
            setChecked("autotag-multiplatform", state.config.multiplatform);
        }
        if (el("autotag-include-subfolders")) {
            setChecked("autotag-include-subfolders", state.config.includeSubfolders !== false);
        }
        if (el("autotag-parse-filename")) {
            setChecked("autotag-parse-filename", state.config.parseFilename);
        }
        setValue("autotag-title-regex", state.config.titleRegex || "");
        // Manual custom intake path is intentionally disabled.
        // if (el("autotag-custom-path")) {
        //     const defaultIntakePath = String(state.settingsCache?.downloadLocation || "").trim();
        //     setValue("autotag-custom-path", state.config.customPath || defaultIntakePath);
        // }
        // Playlist intake is intentionally disabled for AutoTag manual runs.
        // if (el("autotag-playlist-path")) {
        //     setValue("autotag-playlist-path", state.config.playlistPath || "");
        // }
        if (el("autotag-strictness")) {
            setValue("autotag-strictness", state.config.strictness ?? DEFAULT_CONFIG.strictness);
        }
        if (el("autotag-match-duration")) {
            setChecked("autotag-match-duration", state.config.matchDuration ?? DEFAULT_CONFIG.matchDuration);
        }
        if (el("autotag-max-duration-difference")) {
            setValue("autotag-max-duration-difference", state.config.maxDurationDifference ?? DEFAULT_CONFIG.maxDurationDifference);
        }
        if (el("autotag-multiple-matches")) {
            setValue("autotag-multiple-matches", state.config.multipleMatches);
        }
        if (el("autotag-track-zeroes")) {
            setValue("autotag-track-zeroes", state.config.trackNumberLeadingZeroes);
        }
        setValue("autotag-id3-lang", state.config.id3CommLang || "");
        setValue("autotag-sep-id3", state.config.separators.id3 || ", ");
        setValue("autotag-sep-mp4", state.config.separators.mp4 || ", ");
        setValue("autotag-sep-vorbis", state.config.separators.vorbis || "");
        setValue("autotag-styles-options", state.config.stylesOptions);
        setValue("autotag-styles-id3", state.config.stylesCustomTag.id3);
        setValue("autotag-styles-vorbis", state.config.stylesCustomTag.vorbis);
        setValue("autotag-styles-mp4", state.config.stylesCustomTag.mp4);
        setValue("autotag-mood-id3", state.config.moodCustomTag?.id3 || "MOOD");
        setValue("autotag-mood-vorbis", state.config.moodCustomTag?.vorbis || "MOOD");
        setValue("autotag-mood-mp4", state.config.moodCustomTag?.mp4 || "MOOD");
        if (!Number.isFinite(state.config.moveSuccessLibraryFolderId)) {
            state.config.moveSuccessLibraryFolderId = null;
        }
        setValue(
            "autotag-move-success-library",
            state.config.moveSuccessLibraryFolderId == null ? "" : String(state.config.moveSuccessLibraryFolderId)
        );
        const releasePreference = String(state.config.manualReleasePreference || "album").toLowerCase() === "single"
            ? "single"
            : "album";
        const releaseControl = document.querySelector(`input[name="manualReleasePreference"][value="${releasePreference}"]`);
        if (releaseControl instanceof HTMLInputElement) {
            releaseControl.checked = true;
        }
        setChecked("enableFolderUniformityWorkflow", state.config.enhancement.folderUniformity.enabled);
        updateGapFillingFolderSummary(state.config.enhancement.gapFilling.folderIds ?? []);
        const enhancementRecognitionMethod = state.config.enhancement.gapFilling.forceFingerprint ? "fingerprint" : "id-first";
        const enhancementRecognitionControl = document.querySelector(`input[name="enhancementRecognitionMethod"][value="${enhancementRecognitionMethod}"]`);
        if (enhancementRecognitionControl instanceof HTMLInputElement) {
            enhancementRecognitionControl.checked = true;
        }
        setChecked("enforceFolderStructure", state.config.enhancement.folderUniformity.enforceFolderStructure);
        setChecked("folderUniformityIncludeSubfolders", state.config.enhancement.folderUniformity.includeSubfolders);
        setChecked("moveMisplacedFiles", state.config.enhancement.folderUniformity.moveMisplacedFiles);
        setChecked("mergeIntoExistingDestinationFolders", state.config.enhancement.folderUniformity.mergeIntoExistingDestinationFolders);
        setChecked("renameFilesToTemplate", state.config.enhancement.folderUniformity.renameFilesToTemplate);
        setChecked("removeEmptyFolders", state.config.enhancement.folderUniformity.removeEmptyFolders);
        setChecked("mergeNoAudioArtistFolders", state.config.enhancement.folderUniformity.mergeNoAudioArtistFolders);
        setChecked("reconcileOrphanArtistFolders", state.config.enhancement.folderUniformity.reconcileOrphanArtistFolders);
        setChecked("quarantineNoAudioDirectories", state.config.enhancement.folderUniformity.quarantineNoAudioDirectories);
        setChecked("resolveSameTrackQualityConflicts", state.config.enhancement.folderUniformity.resolveSameTrackQualityConflicts);
        setChecked("keepBothOnUnresolvedConflicts", state.config.enhancement.folderUniformity.keepBothOnUnresolvedConflicts);
        setChecked("folderUniformityOnlyMoveWhenTagged", state.config.enhancement.folderUniformity.onlyMoveWhenTagged);
        setChecked("folderUniformityOnlyFullTrackSets", state.config.enhancement.folderUniformity.onlyReorganizeAlbumsWithFullTrackSets);
        setChecked("folderUniformitySkipCompilationFolders", state.config.enhancement.folderUniformity.skipCompilationFolders);
        setChecked("folderUniformitySkipVariousArtistsFolders", state.config.enhancement.folderUniformity.skipVariousArtistsFolders);
        setChecked("folderUniformityGenerateReport", state.config.enhancement.folderUniformity.generateReconciliationReport);
        setChecked("folderUniformityUseShazamForUntaggedFiles", state.config.enhancement.folderUniformity.useShazamForUntaggedFiles);
        setValue("folderUniformityDuplicateConflictPolicy", state.config.enhancement.folderUniformity.duplicateConflictPolicy || "keep_best");
        setChecked("runFolderUniformityDedupe", state.config.enhancement.folderUniformity.runDedupe);
        setChecked("folderUniformityUseShazamForDedupe", state.config.enhancement.folderUniformity.useShazamForDedupe);
        setValue("folderUniformityDuplicatesFolderName", state.config.enhancement.folderUniformity.duplicatesFolderName || "%duplicates%");
        updateFolderUniformityFolderSummary(state.config.enhancement.folderUniformity.folderIds ?? []);
        setChecked("enableSidecarsWorkflow", state.config.enhancement.sidecars.enabled);
        setChecked("upgradeLowResolutionCovers", state.config.enhancement.coverMaintenance.upgradeLowResolutionCovers);
        setValue("coverMinResolution", state.config.enhancement.coverMaintenance.minResolution ?? 500);
        setChecked("replaceMissingCovers", state.config.enhancement.coverMaintenance.replaceMissingEmbeddedCovers);
        setChecked("syncExternalCovers", state.config.enhancement.coverMaintenance.syncExternalCovers);
        setChecked("queueAnimatedArtwork", state.config.enhancement.coverMaintenance.queueAnimatedArtwork);
        setChecked("renameExistingAnimatedArtwork", state.config.enhancement.coverMaintenance.renameExistingAnimatedArtwork !== false);
        setChecked("overwriteExistingAnimatedArtwork", state.config.enhancement.coverMaintenance.overwriteExistingAnimatedArtwork === true);
        setChecked("removeOldAnimatedArtwork", state.config.enhancement.coverMaintenance.removeOldAnimatedArtwork === true);
        setChecked("useShazamForUntaggedCovers", state.config.enhancement.coverMaintenance.useShazamForUntaggedFiles === true);
        updateCoverMaintenanceFolderSummary(state.config.enhancement.coverMaintenance.folderIds ?? []);
        setValue("coverWorkerCount", state.config.enhancement.coverMaintenance.workerCount ?? 8);
        setChecked("flagDuplicates", state.config.enhancement.qualityChecks.flagDuplicates);
        setChecked("flagMissingTags", state.config.enhancement.qualityChecks.flagMissingTags);
        setChecked("flagMismatchedMetadata", state.config.enhancement.qualityChecks.flagMismatchedMetadata);
        setChecked("qualityChecksUseShazamForDedupe", state.config.enhancement.qualityChecks.useShazamForDedupe);
        setValue("qualityChecksDuplicatesFolderName", state.config.enhancement.qualityChecks.duplicatesFolderName || "%duplicates%");
        // The checks target library is never restored: each run starts with no library selected.
        refreshQualityChecksLibraryPicker();
        state.config.enhancement.qualityChecks.technicalProfiles = normalizeTechnicalProfiles(
            state.config.enhancement.qualityChecks.technicalProfiles
        );
        setChecked("enhancementQueueAtmosAlternatives", state.config.enhancement.qualityChecks.queueAtmosAlternatives);
        setChecked("enhancementQueueLyricsRefresh", state.config.enhancement.sidecars.queueLyricsRefresh);
        setChecked("enhancementRemoveLineSyncedTtml", state.config.enhancement.sidecars.removeLineSyncedTtml);
        setChecked("enhancementRewriteLineSyncedTtml", state.config.enhancement.sidecars.rewriteLineSyncedTtml);
        setChecked("enhancementQueueTechnicalProfileUpgrades", state.config.enhancement.qualityChecks.queueTechnicalProfileUpgrades);
        renderEnhancementTechnicalProfilesCatalog();
        void refreshEnhancementTechnicalProfiles();
        setChecked("autotag-capitalize-genres", state.config.capitalizeGenres);

        updateConditionalSections();
        renderPlatformOptions();
        loadItunesArtOptions();
        storeSelectedPlatforms();
        updateEnhancementRunScopeState();
        bindRecentDownloadTargetHint();
    }

    function normalizeStoredProfileId(value) {
        const normalized = typeof value === "string" ? value.trim() : "";
        return normalized.length > 0 ? normalized : null;
    }

    function loadStoredActiveProfileId() {
        try {
            const stored = normalizeStoredProfileId(localStorage.getItem(AUTOTAG_ACTIVE_PROFILE_KEY));
            if (stored) {
                return stored;
            }

            return normalizeStoredProfileId(globalThis.__userPrefsData?.autoTagActiveProfileId);
        } catch (error) {
            console.warn("Failed to load active AutoTag profile selection", error);
            return normalizeStoredProfileId(globalThis.__userPrefsData?.autoTagActiveProfileId);
        }
    }

    function persistActiveProfileId(profileId) {
        try {
            if (profileId) {
                localStorage.setItem(AUTOTAG_ACTIVE_PROFILE_KEY, profileId);
            } else {
                localStorage.removeItem(AUTOTAG_ACTIVE_PROFILE_KEY);
            }
            if (globalThis.UserPrefs) {
                globalThis.UserPrefs.set('autoTagActiveProfileId', profileId || null);
            }
        } catch (error) {
            console.warn("Failed to persist active AutoTag profile selection", error);
        }
    }

    function getProfileById(profileId) {
        const id = typeof profileId === "string" ? profileId.trim() : "";
        if (!id) {
            return null;
        }
        return state.profiles.find((profile) => String(profile?.id || "").toLowerCase() === id.toLowerCase()) || null;
    }

    function getActiveProfile() {
        return getProfileById(state.activeProfileId);
    }

    function getActiveProfileName() {
        const profile = getActiveProfile();
        if (profile?.name) {
            return profile.name;
        }
        const inputName = el("autotag-profile-name")?.value?.trim();
        return inputName || null;
    }

    function formatCoverMaintenancePolicySummary() {
        ensureEnhancementDefaults();
        const policy = resolveCoverMaintenancePolicyFromTechnical(readArtworkSettingsFromUI());
        const targetPolicy = policy.targetPolicy;
        if (targetPolicy.mode === "platform" && targetPolicy.platformName) {
            return `Cover target: inherit ${targetPolicy.platformName} art_resolution (${targetPolicy.resolution}px).`;
        }

        return `Cover target: manual ${targetPolicy.resolution}px.`;
    }

    function updateActiveProfileSummary() {
        const summaryField = el("autotag-profile-summary");
        if (!summaryField) {
            return;
        }

        const activeProfile = getActiveProfile();
        if (!state.activeProfileId || !activeProfile) {
            summaryField.textContent = "No active profile loaded.";
            return;
        }

        const profileName = activeProfile.name || getActiveProfileName() || "Active profile";
        summaryField.textContent = `${profileName} • ${formatCoverMaintenancePolicySummary()}`;
    }

    function hasLoadedActiveProfile() {
        return !!(state.activeProfileId && getActiveProfile());
    }

    function ensureLoadedActiveProfile() {
        if (hasLoadedActiveProfile()) {
            return true;
        }

        const selectedProfile = getSelectedProfile();
        if (selectedProfile && applyLoadedProfile(selectedProfile)) {
            return true;
        }

        if (Array.isArray(state.profiles) && state.profiles.length > 0) {
            return restoreActiveProfileSelection();
        }

        return false;
    }

    function activateProfilesTab() {
        const profilesTab = el("autotag-profiles-tab");
        if (!profilesTab) {
            return;
        }
        if (profilesTab.classList.contains("active")) {
            return;
        }
        if (globalThis.bootstrap?.Tab) {
            new bootstrap.Tab(profilesTab).show();
            return;
        }
        profilesTab.click();
    }

    function getActiveAutoTagTabTarget() {
        const activeTab = document.querySelector("#autotagTabs .nav-link.active");
        return String(activeTab?.dataset?.bsTarget || "").trim() || null;
    }

    // Storage for the remembered tab is owned by tab-preferences.js. This module only
    // reads it: the generic shown.bs.tab handler does the writing, and the restore below
    // exists purely to activate the tab earlier than DOMContentLoaded.
    function isRememberTabsPreferenceEnabled() {
        return globalThis.TabPreferences?.isEnabled?.() !== false;
    }

    function getAutoTagTabPreferenceKey() {
        return globalThis.TabPreferences?.keyFor?.("autotagTabs") || "";
    }

    function normalizeRequestedTabSelector(value) {
        const normalized = String(value || "").trim();
        if (!normalized) {
            return "";
        }

        return normalized.startsWith("#") ? normalized : `#${normalized}`;
    }

    function getRequestedTabSelector() {
        try {
            const fromQuery = new URLSearchParams(globalThis.location.search || "").get("tab");
            const targetFromQuery = normalizeRequestedTabSelector(fromQuery);
            if (targetFromQuery) {
                return targetFromQuery;
            }

            return normalizeRequestedTabSelector(String(globalThis.location.hash || "").replace(/^#/, ""));
        } catch {
            return "";
        }
    }

    function hasExplicitRequestedAutoTagTab() {
        const requestedTarget = getRequestedTabSelector();
        if (!requestedTarget) {
            return false;
        }

        const requestedTab = findAutoTagTabByTarget(requestedTarget);
        return requestedTab instanceof HTMLButtonElement && !requestedTab.disabled;
    }

    function restoreRememberedAutoTagTabSelection() {
        if (!isRememberTabsPreferenceEnabled()) {
            return false;
        }
        if (hasExplicitRequestedAutoTagTab()) {
            return false;
        }

        const key = getAutoTagTabPreferenceKey();
        if (!key) {
            return false;
        }

        const storedTarget = globalThis.TabPreferences?.read?.(key) || "";
        if (!storedTarget) {
            return false;
        }

        return activateAutoTagTabByTarget(storedTarget);
    }

    function keepAutoTagTabVisible(tab) {
        if (!(tab instanceof HTMLElement) || typeof tab.scrollIntoView !== "function") {
            return;
        }
        if (typeof globalThis.matchMedia === "function" && !globalThis.matchMedia("(max-width: 992px)").matches) {
            return;
        }
        tab.scrollIntoView({
            behavior: "smooth",
            block: "nearest",
            inline: "center"
        });
    }

    function findAutoTagTabByTarget(targetSelector) {
        const normalized = String(targetSelector || "").trim();
        if (!normalized) {
            return null;
        }

        const tabs = Array.from(document.querySelectorAll("#autotagTabs .nav-link"));
        return tabs.find((tab) => tab?.dataset?.bsTarget === normalized) || null;
    }

    function activateAutoTagTabByTarget(targetSelector) {
        const tab = findAutoTagTabByTarget(targetSelector);
        if (!(tab instanceof HTMLButtonElement) || tab.disabled) {
            return false;
        }

        if (tab.classList.contains("active")) {
            return true;
        }

        if (globalThis.bootstrap?.Tab) {
            new bootstrap.Tab(tab).show();
            return true;
        }

        tab.click();
        return true;
    }

    function guardProfileLockedTabNavigation(eventTarget, event) {
        if (!(eventTarget instanceof HTMLElement)) {
            return false;
        }

        const tab = eventTarget.closest("#autotagTabs .nav-link");
        if (!(tab instanceof HTMLButtonElement)) {
            return false;
        }

        const isProfilesTab = tab.id === "autotag-profiles-tab";
        if (isProfilesTab || ensureLoadedActiveProfile()) {
            return false;
        }

        event.preventDefault();
        event.stopPropagation();
        activateProfilesTab();
        if (state.profilesLoaded && (!Array.isArray(state.profiles) || state.profiles.length === 0)) {
            showToast("Create and load a profile to unlock the other tabs.", "warning");
        }
        return true;
    }

    function bindProfileTabNavigationGuards() {
        const tabs = el("autotagTabs");
        if (!tabs) {
            return;
        }

        tabs.addEventListener("click", (event) => {
            guardProfileLockedTabNavigation(event.target, event);
        });

        tabs.addEventListener("show.bs.tab", (event) => {
            guardProfileLockedTabNavigation(event.target, event);
        });

        tabs.addEventListener("shown.bs.tab", (event) => {
            keepAutoTagTabVisible(event.target);
        });
    }

    function applyProfileSelectionGuards() {
        const hasActiveProfile = ensureLoadedActiveProfile();
        document.querySelectorAll("#autotagTabs .nav-link").forEach((tab) => {
            const isProfilesTab = tab.id === "autotag-profiles-tab";
            const disabled = !hasActiveProfile && !isProfilesTab;
            tab.disabled = disabled;
            tab.classList.toggle("disabled", disabled);
            tab.setAttribute("aria-disabled", disabled ? "true" : "false");
            if (disabled) {
                tab.title = "Select and load a profile to unlock this tab.";
            } else {
                tab.removeAttribute("title");
            }
        });

        if (!hasActiveProfile) {
            const activeTarget = getActiveAutoTagTabTarget();
            if (activeTarget && activeTarget !== "#autotag-profiles-panel") {
                state.lockedTabTarget = activeTarget;
            }
            activateProfilesTab();
            return;
        }

        if (state.lockedTabTarget && state.lockedTabTarget !== "#autotag-profiles-panel") {
            activateAutoTagTabByTarget(state.lockedTabTarget);
            state.lockedTabTarget = null;
            return;
        }
        restoreRememberedAutoTagTabSelection();
        state.lockedTabTarget = null;
    }

    function clearProfileAutoSaveState() {
        if (state.profileSaveTimer) {
            clearTimeout(state.profileSaveTimer);
            state.profileSaveTimer = null;
        }
        state.profileSaveInFlight = false;
        state.profileSaveQueued = false;
        state.profileSaveDirty = false;
    }

    function isProfileAutoSaveTarget(target) {
        if (!(target instanceof HTMLInputElement || target instanceof HTMLSelectElement || target instanceof HTMLTextAreaElement)) {
            return false;
        }
        if (!target.closest("#autotagTabsContent")) {
            return false;
        }
        if (target.closest("#autotag-folders-panel") || target.closest("#personalGenrePage")) {
            return false;
        }
        return target.id !== "autotag-profile-select";
    }

    async function flushProfileAutoSave() {
        if (!state.activeProfileId || !state.profileSaveDirty) {
            return;
        }
        if (state.profileSaveInFlight) {
            state.profileSaveQueued = true;
            return;
        }
        state.profileSaveInFlight = true;
        state.profileSaveDirty = false;
        if (state.profileSaveTimer) {
            clearTimeout(state.profileSaveTimer);
            state.profileSaveTimer = null;
        }
        try {
            await upsertProfileFromUi({ silent: true, requireActiveProfile: true, reconcileUi: false });
        } catch (error) {
            state.profileSaveDirty = true;
            console.warn("Auto-saving active AutoTag profile failed", error);
        } finally {
            state.profileSaveInFlight = false;
            if (state.profileSaveQueued) {
                state.profileSaveQueued = false;
                scheduleProfileAutoSave();
            }
        }
    }

    function scheduleProfileAutoSave() {
        if (!state.activeProfileId) {
            return;
        }
        state.profileSaveDirty = true;
        if (state.profileSaveTimer) {
            clearTimeout(state.profileSaveTimer);
        }
        state.profileSaveTimer = setTimeout(() => {
            flushProfileAutoSave();
        }, PROFILE_AUTOSAVE_DEBOUNCE_MS);
    }

    function setActiveProfileId(profileId, options = {}) {
        const { persist = true } = options;
        const normalized = typeof profileId === "string" && profileId.trim().length > 0
            ? profileId.trim()
            : null;
        if (!normalized) {
            clearProfileAutoSaveState();
        }
        state.activeProfileId = normalized;
        if (persist) {
            persistActiveProfileId(normalized);
        }
        applyProfileSelectionGuards();
        updateActiveProfileSummary();
    }

    function applyLoadedProfile(profile) {
        if (!profile) {
            return false;
        }
        const profileId = profile.id || profile.Id || "";
        const select = el("autotag-profile-select");
        if (select) {
            select.value = profileId;
        }
        const autoTagData = profile.autoTag
            || profile.AutoTag
            || {};
        applyProfileConfig(autoTagData);
        applyFolderStructureToUI(profile.folderStructure || profile.FolderStructure);
        applyTechnicalSettingsToUI(profile.technical || profile.Technical);
        applyProfileScopedExtrasToUI(autoTagData);
        const nameInput = el("autotag-profile-name");
        if (nameInput) {
            nameInput.value = profile.name || profile.Name || "";
        }
        setActiveProfileId(profileId || null);
        return true;
    }

    function restoreActiveProfileSelection() {
        const storedProfileId = normalizeStoredProfileId(state.activeProfileId) || loadStoredActiveProfileId();
        const profile = storedProfileId ? getProfileById(storedProfileId) : null;
        if (profile) {
            return applyLoadedProfile(profile);
        }

        const select = el("autotag-profile-select");
        if (select) {
            select.value = "";
        }

        // Do not silently load a different profile.
        // Rule: only the last loaded profile is auto-restored.
        // If it cannot be loaded, keep tabs locked and stay on the first tab (Profiles).
        if (!storedProfileId) {
            state.activeProfileId = null;
            clearProfileAutoSaveState();
            updateActiveProfileSummary();
        }

        return false;
    }

    async function savePreferences() {
        const activeProfileName = getActiveProfileName();
        if (!activeProfileName) {
            showToast("Select and load a profile before saving preferences.", "warning");
            return;
        }
        const config = readConfigFromUI();
        state.config = config;
        try {
            if (state.profileSaveTimer) {
                clearTimeout(state.profileSaveTimer);
                state.profileSaveTimer = null;
            }
            state.profileSaveDirty = false;
            await upsertProfileFromUi({
                silent: true,
                requireActiveProfile: true,
                applyToRuntime: true
            });
            showToast(`Preferences saved for profile "${activeProfileName}".`, "success");
        } catch (error) {
            console.error("Failed to save AutoTag preferences.", error);
            showToast(`Failed to save preferences for profile "${activeProfileName}".`, "error");
        }
    }

    function resolveProfileMergeDefaults(merged, savedConfig) {
        // Inheritance must be resolved from the SAVED profile before defaults
        // are considered: a profile saved before the independent Style switch
        // existed carries no mergeStyles, and cloning DEFAULT_CONFIG first
        // would silently turn its Style merge on even when the saved Genre
        // merge was off.
        if (savedConfig?.mergeStyles === undefined) {
            merged.mergeStyles = savedConfig?.mergeGenres ?? true;
        }
        if (savedConfig?.mergeMoods === undefined) {
            merged.mergeMoods = false;
        }
        return merged;
    }

    function applyProfileConfig(config) {
        const merged = structuredClone(DEFAULT_CONFIG);
        Object.assign(merged, config || {});
        resolveProfileMergeDefaults(merged, config || {});
        // Preserve configured custom values; shared option defaults fill unset preferences.
        merged.custom = structuredClone(config?.custom || {});
        migrateLegacyOrganizerConfig(merged);
        normalizeMergedProfileConfig(merged);
        state.config = merged;
        ensureCustomDefaults();
        ensurePlatformCustomDefaults();
        syncEnhancementTagsWithEnrichment();
        loadConfigToUI();
    }

    function normalizeMergedProfileConfig(config) {
        ensureProfileConfigDefaults(config);
        normalizeTracknameTemplateConfig(config);
        delete config.moveSuccessMode;
        const moveSuccessLibraryId = Number.parseInt(String(config.moveSuccessLibraryFolderId ?? ""), 10);
        config.moveSuccessLibraryFolderId = Number.isFinite(moveSuccessLibraryId) ? moveSuccessLibraryId : null;
        delete config.moveSuccess;
        delete config.moveSuccessPath;
        delete config.moveFailed;
        delete config.moveFailedPath;
        ensureEffectivePlatforms(config);
        config.tags = normalizeAutoTagSelectionList(Array.isArray(config.tags) ? config.tags : []);
        config.downloadTags = removeLyricsSelectionTags(Array.isArray(config.downloadTags) ? config.downloadTags : []);
        config.gapFillTags = normalizeAutoTagSelectionList(Array.isArray(config.gapFillTags) ? config.gapFillTags : []);
        config.overwriteTags = normalizeOverwriteTags(Array.isArray(config.overwriteTags) ? config.overwriteTags : []);
    }

    function normalizeTracknameTemplateConfig(config) {
        if (!config || typeof config !== "object") {
            return;
        }

        const legacyKeys = ["filenameTemplate", "albumTracknameTemplate", "playlistTracknameTemplate"];
        if (!String(config.tracknameTemplate || "").trim()) {
            const legacyTemplate = legacyKeys
                .map((key) => String(config[key] || "").trim())
                .find((value) => value.length > 0);
            if (legacyTemplate) {
                config.tracknameTemplate = legacyTemplate;
            }
        }

        legacyKeys.forEach((key) => delete config[key]);
    }

    function migrateLegacyOrganizerConfig(config) {
        const legacyOrganizer = config.organizer && typeof config.organizer === "object"
            ? config.organizer
            : null;
        if (config.enhancement?.folderUniformity && typeof config.enhancement.folderUniformity.onlyMoveWhenTagged !== "boolean") {
            config.enhancement.folderUniformity.onlyMoveWhenTagged = legacyOrganizer?.onlyMoveWhenTagged === true;
        }
        delete config.organizer;
    }

    function ensureProfileConfigDefaults(config) {
        if (!config.separators) {
            config.separators = structuredClone(DEFAULT_CONFIG.separators);
        }
        if (!config.stylesCustomTag) {
            config.stylesCustomTag = structuredClone(DEFAULT_CONFIG.stylesCustomTag);
        }
        if (config.mergeStyles === undefined) {
            config.mergeStyles = config.mergeGenres ?? true;
        }
        if (config.mergeMoods === undefined) {
            config.mergeMoods = false;
        }
        if (!config.moodCustomTag) {
            config.moodCustomTag = structuredClone(DEFAULT_CONFIG.moodCustomTag);
        }
        if (!config.custom) {
            config.custom = {};
        }
    }

    function storeSelectedPlatforms() {
        try {
            localStorage.setItem(AUTOTAG_SELECTED_PLATFORMS_KEY, JSON.stringify(state.config.platforms || []));
            if (globalThis.UserPrefs) globalThis.UserPrefs.set('autoTagSelectedPlatforms', state.config.platforms || []);
            globalThis.dispatchEvent(new CustomEvent("autotagPlatformsChanged", {
                detail: { platforms: state.config.platforms || [] }
            }));
        } catch (error) {
            console.warn("Failed to persist AutoTag platform selection", error);
        }
    }

    function isTagSupported(tag) {
        if (!state.platforms.length) {
            return true;
        }
        if (tag === "metaTags") {
            return true;
        }
        if (tag === "artistCountry" || tag === "artistCity" || tag === "artistRegion" || tag === "artistLanguage") {
            // Common artist-enrichment fields are collected by the shared metadata pipeline,
            // not by individual track providers.
            return true;
        }
        if (TAGS.some((definition) => definition.tag === tag && definition.sharedSongDetails === true)) {
            return true;
        }
        if (isHiddenSpotifyAudioFeatureTag(tag)) {
            return false;
        }
        const normalizedTag = normalizeTagSelectionToken(tag);
        const platformSupportsTag = (platform, token) =>
            getPlatformSupportedCapabilityTokenSet(platform).has(token)
            || getPlatformCapabilityTokenSet(platform).has(token);
        const activePlatforms = new Set(
            (Array.isArray(state.config.platforms) ? state.config.platforms : [])
                .map((platformId) => String(platformId || "").toLowerCase())
        );
        return state.platforms.some((platform) =>
            activePlatforms.has(String(platform.id || "").toLowerCase()) &&
            (platformSupportsTag(platform, normalizedTag)
                || (normalizedTag === "source" && platformSupportsTag(platform, "trackid")))
        );
    }

    function normalizeTagSupportKey(tag) {
        const normalized = String(tag || "").trim().toLowerCase();
        if (!normalized) {
            return normalized;
        }
        if (normalized === "year" || normalized === "date") {
            return "releaseDate";
        }
        if (normalized === "artists") {
            return "artist";
        }
        if (normalized === "cover") {
            return "albumArt";
        }
        if (normalized === "lyrics") {
            return "unsyncedLyrics";
        }
        if (normalized === "length") {
            return "duration";
        }
        return tag;
    }

    function isHiddenSpotifyAudioFeatureTag(tag) {
        return HIDDEN_SPOTIFY_AUDIO_FEATURE_TAG_SET.has(String(tag || "").toLowerCase());
    }

    async function loadPlatforms() {
        try {
            const response = await fetch("/api/autotag/platforms");
            if (!response.ok) {
                throw new Error("Failed to load platforms");
            }
            const data = await response.json();
            const resolvePlatformFallbackIcon = (platformId) => {
                const normalized = normalizePlatformId(platformId);
                if (!normalized) {
                    return "";
                }

                const iconNameMap = {
                    lastfm: "last-fm"
                };
                if (normalized === "applemusic") {
                    return "/images/icons/applemusic-dark.png";
                }
                const iconName = iconNameMap[normalized] || normalized;
                return `/images/icons/${iconName}.png`;
            };
            state.platforms = (data || []).map((platform) => {
                const platformInfo = platform.platform || {};
                const supportedTags = platform.supportedTags || platformInfo.supportedTags || [];
                const downloadTags = platform.downloadTags || platformInfo.downloadTags || [];
                const platformId = platform.id || platformInfo.id;
                const overrideIcon = platformId === "deezer" ? "/images/icons/deezer.png" : null;
                return {
                    id: platformId,
                    name: platformInfo.name || platform.id,
                    description: platformInfo.description || "",
                    maxThreads: platformInfo.maxThreads ?? 0,
                    requiresAuth: platformInfo.requiresAuth ?? false,
                    supportsLyrics: platform.supportsLyrics === true || platformInfo.supportsLyrics === true,
                    supportedTags,
                    downloadTags,
                    customOptions: platformInfo.customOptions || { options: [] },
                    icon: overrideIcon || platform.icon || "",
                    fallbackIcon: resolvePlatformFallbackIcon(platformId)
                };
            });
            preloadPlatformIcons(state.platforms);
        } catch (error) {
            console.warn("Failed to load AutoTag platforms", error);
            state.platforms = [];
        }
    }

    function hasSpotifyAuthFromPlatformState() {
        if (state.platformAuth?.spotifyConnected === true) {
            return true;
        }

        const spotify = state.platformAuth?.spotify;
        if (!spotify || typeof spotify !== "object") {
            return false;
        }

        const hasCookieAuth = Boolean(
            String(spotify.webPlayerSpDc || "").trim()
        );
        if (hasCookieAuth) {
            return true;
        }

        const activeAccount = String(spotify.activeAccount || "").trim();
        const accounts = Array.isArray(spotify.accounts) ? spotify.accounts : [];
        if (activeAccount && accounts.length > 0) {
            const active = accounts.find((account) =>
                String(account?.name || "").trim().toLowerCase() === activeAccount.toLowerCase());
            if (active) {
                const hasBlobPath = Boolean(
                    String(active.blobPath || "").trim()
                    || String(active.webPlayerBlobPath || "").trim()
                    || String(active.librespotBlobPath || "").trim()
                );
                if (hasBlobPath) {
                    return true;
                }
            }
        }

        return Boolean(
            String(spotify.clientId || "").trim()
            && String(spotify.clientSecret || "").trim()
        );
    }

    function applyStoredPlatformAuthReadiness() {
        const activeAccount = String(state.platformAuth?.spotify?.activeAccount || "").trim() || null;
        state.spotifyStatus = {
            ...state.spotifyStatus,
            connected: hasSpotifyAuthFromPlatformState(),
            activeAccount: activeAccount || state.spotifyStatus.activeAccount || null
        };
        state.authReady = true;
    }

    function buildAuthFetchOptions() {
        return {
            cache: "no-store",
            credentials: "same-origin",
            headers: {
                Accept: "application/json"
            }
        };
    }

    function parseSettledJson(result) {
        if (result.status !== "fulfilled" || !result.value.ok) {
            return null;
        }

        return result.value.json();
    }

    function accountHasAnyBlob(account) {
        if (!account || typeof account !== "object") {
            return false;
        }

        return Boolean(
            String(account.blobPath || "").trim()
            || String(account.webPlayerBlobPath || "").trim()
            || String(account.librespotBlobPath || "").trim()
        );
    }

    function resolveAccountsConnected(accountsData, statusData) {
        const accounts = Array.isArray(accountsData?.accounts) ? accountsData.accounts : [];
        if (accounts.length === 0) {
            return false;
        }

        const activeFromAccounts = String(accountsData?.activeAccount || "").trim();
        const activeFromStatus = String(statusData?.activeAccount || "").trim();
        const activeName = activeFromAccounts || activeFromStatus;
        if (activeName) {
            const active = accounts.find((account) =>
                String(account?.name || "").trim().toLowerCase() === activeName.toLowerCase());
            if (active) {
                return accountHasAnyBlob(active);
            }
        }

        return accounts.some((account) => accountHasAnyBlob(account));
    }

    function resolveStatusConnected(statusData) {
        if (!statusData || typeof statusData !== "object") {
            return false;
        }

        const probeOk = statusData.ok === true
            || statusData.webPlayerOk === true
            || statusData.librespotOk === true;
        const hasBlob = Boolean(
            String(statusData.webPlayerBlobPath || "").trim()
            || String(statusData.librespotBlobPath || "").trim()
        );
        return probeOk && hasBlob;
    }

    async function loadSpotifyStatus() {
        try {
            const fetchOptions = buildAuthFetchOptions();
            const [configResult, accountsResult, statusResult] = await Promise.allSettled([
                fetch("/api/spotify-credentials/config", fetchOptions),
                fetch("/api/spotify-credentials/accounts", fetchOptions),
                fetch("/api/spotify-credentials/status", fetchOptions)
            ]);

            let config = null;
            let accountsData = null;
            let statusData = null;

            config = await parseSettledJson(configResult);
            accountsData = await parseSettledJson(accountsResult);
            statusData = await parseSettledJson(statusResult);

            if (config) {
                state.config.spotify = {
                    clientId: config.clientId || null,
                    clientSecret: config.clientSecret || null
                };
            }

            const hasConfig = Boolean(config && (
                config.hasConfig === true
                || (config.clientId && config.clientSecretSaved)
            ));
            const hasAccounts = resolveAccountsConnected(accountsData, statusData);
            const hasStatus = resolveStatusConnected(statusData);
            const hasPlatformAuth = hasSpotifyAuthFromPlatformState();
            const activeAccountFromPlatform = String(state.platformAuth?.spotify?.activeAccount || "").trim() || null;
            const activeAccountFromAccounts = String(accountsData?.activeAccount || "").trim() || null;
            const activeAccountFromStatus = String(statusData?.activeAccount || "").trim() || null;
            const activeAccount = activeAccountFromAccounts || activeAccountFromStatus || activeAccountFromPlatform;

            state.spotifyStatus = {
                connected: hasStatus || hasAccounts || hasConfig || hasPlatformAuth,
                activeAccount
            };
        } catch (error) {
            console.warn("Failed to load Spotify config status", error);
        }
    }

    async function loadStoredAuth() {
        try {
            const response = await fetch("/api/platform-auth", buildAuthFetchOptions());
            if (!response.ok) {
                return null;
            }

            const data = await response.json();
            state.platformAuth = data || {};
            return data;
        } catch (error) {
            console.warn("Failed to load platform auth state", error);
            state.platformAuth = {};
            return null;
        }
    }

    function isPlatformConnected(platformKey) {
        const key = String(platformKey || "").toLowerCase().replaceAll(/\s+/g, "");
        const auth = state.platformAuth || {};
        if (key === "discogs") {
            return auth.discogs?.tokenSaved === true;
        }
        if (key === "bpmsupreme") {
            return Boolean(auth.bpmSupreme?.email && auth.bpmSupreme?.passwordSaved === true);
        }
        if (key === "lastfm") {
            return Boolean(auth.lastFm?.hasApiKey || auth.lastFm?.apiKey);
        }
        if (key === "applemusic") {
            return Boolean(auth.appleMusic?.sessionReady);
        }
        if (key === "itunes") {
            return Boolean(auth.appleMusic?.sessionReady);
        }
        if (key === "plex") {
            return Boolean(auth.plex?.url && auth.plex?.tokenSaved === true);
        }
        if (key === "jellyfin") {
            return Boolean(auth.jellyfin?.url && auth.jellyfin?.apiKeySaved === true);
        }
        if (key === "beatport") {
            return auth.beatport?.connected === true;
        }
        return false;
    }

    function isPlatformAuthenticated(platformId) {
        const key = String(platformId || "").toLowerCase().replaceAll(/\s+/g, "");
        if (!key) {
            return false;
        }
        if (key === "spotify") {
            return state.spotifyStatus.connected === true;
        }
        return isPlatformConnected(key);
    }

    function canEnablePlatform(platform) {
        if (!platform?.requiresAuth) {
            return true;
        }
        if (!state.authReady) {
            return false;
        }
        return isPlatformAuthenticated(platform.id);
    }

    function mergeStoredAuth(config, data) {
        if (!data) {
            return;
        }

        if (data.spotify) {
            const currentSpotify = config.spotify || {};
            config.spotify = {
                clientId: currentSpotify.clientId || data.spotify.clientId || null,
                clientSecret: currentSpotify.clientSecret || data.spotify.clientSecret || null
            };
        }
    }

    function readConfigFromUI() {
        // The retired genre limit is no longer exposed in the profile runtime
        // card. Carry the stored value forward so saving an old profile does not
        // overwrite it with a default; the value is not applied to a run.
        const storedGenreIntelligence = state.config.genreIntelligence || {};
        state.config.genreIntelligence = {
            enabled: el("autotagGenreIntelligenceEnabled")?.checked === true,
            maxGenres: storedGenreIntelligence.maxGenres ?? 3,
            preserveUnmappedTags: el("autotagGenreIntelligenceProviderFallback")?.checked !== false,
            includeParentGenres: el("autotagGenreIntelligenceIncludeParents")?.checked === true,
            writeSubstyle: false,
            writeContext: el("autotagGenreIntelligenceWriteContext")?.checked === true,
            writeMood: el("autotagGenreIntelligenceWriteMood")?.checked === true,
            writeScene: el("autotagGenreIntelligenceWriteScene")?.checked === true
        };
        ensureCustomDefaults();
        ensurePlatformCustomDefaults();
        ensureEnhancementDefaults();
        readTagSelectionsFromUi();

        const getChecked = (id, fallback = false) => el(id)?.checked ?? fallback;
        const getValue = (id, fallback = "") => el(id)?.value ?? fallback;

        readAutoTagConfigSections(getChecked, getValue);
        ensureEffectivePlatforms(state.config);

        return state.config;
    }

    function readTagSelectionsFromUi() {
        const sharedTags = normalizeAutoTagSelectionList(
            getCheckedTags("tags").length ? getCheckedTags("tags") : getCheckedTags("gapFillTags")
        );
        state.config.tags = sharedTags;
        state.config.downloadTags = normalizeDownloadTags(getCheckedTags("downloadTags"));
        state.config.gapFillTags = sharedTags.slice();
        state.config.overwriteTags = normalizeOverwriteTags(getCheckedTags("overwriteTags"));
        syncEnhancementTagsWithEnrichment();
    }

    function readAutoTagConfigSections(getChecked, getValue) {
        readBaseAutoTagConfig(getChecked, getValue);
        readMatchingAndTagFormattingConfig(getChecked, getValue);
        readMoveAndFolderUniformityConfig(getChecked, getValue);
        readCoverAndQualityEnhancementConfig(getChecked, getValue);
        readFinalAutoTagConfig(getChecked, getValue);
    }

    function readBaseAutoTagConfig(getChecked, getValue) {
        state.config.overwrite = getChecked("autotag-overwrite", state.config.overwrite);
        state.config.id3v24 = getChecked("autotag-id3v24", state.config.id3v24);
        state.config.editionConflictReview = getChecked("autotag-edition-conflict-review", state.config.editionConflictReview);
        state.config.shortTitle = getChecked("autotag-short-title", state.config.shortTitle);
        const saveArtworkEnabled = getChecked(
            "saveArtwork",
            state.config.saveArtwork ?? false
        );
        state.config.saveArtwork = saveArtworkEnabled;
        state.config.mergeGenres = getChecked("autotag-merge-genres", state.config.mergeGenres);
        state.config.mergeStyles = getChecked("autotag-merge-styles", state.config.mergeStyles ?? state.config.mergeGenres);
        state.config.mergeMoods = getChecked("autotag-merge-moods", state.config.mergeMoods ?? false);
        state.config.camelot = getChecked("autotag-camelot", state.config.camelot);
        state.config.skipTagged = el("autotag-skip-tagged")
            ? getChecked("autotag-skip-tagged", state.config.skipTagged)
            : DEFAULT_CONFIG.skipTagged;
        if (el("autotag-multiplatform")) {
            state.config.multiplatform = getChecked("autotag-multiplatform", state.config.multiplatform);
        }
        state.config.includeSubfolders = el("autotag-include-subfolders")
            ? getChecked("autotag-include-subfolders", state.config.includeSubfolders)
            : DEFAULT_CONFIG.includeSubfolders;
        if (el("autotag-parse-filename")) {
            state.config.parseFilename = getChecked("autotag-parse-filename", state.config.parseFilename);
        }
        state.config.titleRegex = getValue("autotag-title-regex", state.config.titleRegex || "").trim() || null;
        // Manual custom intake path is intentionally disabled.
        // state.config.customPath = el("autotag-custom-path")
        //     ? getValue("autotag-custom-path", state.config.customPath || "").trim() || null
        //     : null;
        state.config.customPath = null;
        // Playlist intake is intentionally disabled for AutoTag manual runs.
        // if (el("autotag-playlist-path")) {
        //     state.config.playlistPath = getValue("autotag-playlist-path", state.config.playlistPath || "").trim() || null;
        // }
    }

    function readMatchingAndTagFormattingConfig(getChecked, getValue) {
        if (el("autotag-strictness")) {
            const parsedStrictness = Number.parseFloat(getValue("autotag-strictness", state.config.strictness));
            if (Number.isFinite(parsedStrictness)) {
                state.config.strictness = Math.max(0, Math.min(1, parsedStrictness));
            }
        }
        if (el("autotag-match-duration")) {
            state.config.matchDuration = getChecked("autotag-match-duration", state.config.matchDuration);
        }
        if (el("autotag-max-duration-difference")) {
            const parsedMaxDurationDifference = Number.parseInt(
                getValue("autotag-max-duration-difference", state.config.maxDurationDifference),
                10
            );
            if (Number.isFinite(parsedMaxDurationDifference) && parsedMaxDurationDifference >= 0) {
                state.config.maxDurationDifference = parsedMaxDurationDifference;
            }
        }
        if (el("autotag-multiple-matches")) {
            state.config.multipleMatches = getValue("autotag-multiple-matches", state.config.multipleMatches);
        }
        if (el("autotag-track-zeroes")) {
            state.config.trackNumberLeadingZeroes = Number.parseInt(getValue("autotag-track-zeroes", state.config.trackNumberLeadingZeroes), 10) || 0;
        }
        state.config.id3CommLang = getValue("autotag-id3-lang", state.config.id3CommLang || "").trim() || null;
        state.config.separators.id3 = getValue("autotag-sep-id3", state.config.separators.id3 || ", ") || ", ";
        state.config.separators.mp4 = getValue("autotag-sep-mp4", state.config.separators.mp4 || ", ") || ", ";
        state.config.separators.vorbis = getValue("autotag-sep-vorbis", state.config.separators.vorbis || "") || null;
        state.config.stylesOptions = getValue("autotag-styles-options", state.config.stylesOptions);
        state.config.stylesCustomTag = {
            id3: getValue("autotag-styles-id3", state.config.stylesCustomTag?.id3 || "STYLE") || "STYLE",
            vorbis: getValue("autotag-styles-vorbis", state.config.stylesCustomTag?.vorbis || "STYLE") || "STYLE",
            mp4: getValue("autotag-styles-mp4", state.config.stylesCustomTag?.mp4 || "STYLE") || "STYLE"
        };
        state.config.moodCustomTag = {
            id3: getValue("autotag-mood-id3", state.config.moodCustomTag?.id3 || "MOOD") || "MOOD",
            vorbis: getValue("autotag-mood-vorbis", state.config.moodCustomTag?.vorbis || "MOOD") || "MOOD",
            mp4: getValue("autotag-mood-mp4", state.config.moodCustomTag?.mp4 || "MOOD") || "MOOD"
        };
        state.config.conflictResolution = getChecked(
            "conflictShazamGate",
            String(state.config.conflictResolution || "").toLowerCase() === "shazam"
        )
            ? "shazam"
            : null;
    }

    function readMoveAndFolderUniformityConfig(getChecked, getValue) {
        const moveSuccessLibraryRaw = getValue("autotag-move-success-library", state.config.moveSuccessLibraryFolderId ?? "");
        const moveSuccessLibraryIdParsed = Number.parseInt(String(moveSuccessLibraryRaw || "").trim(), 10);
        const moveSuccessLibraryFolderId = Number.isFinite(moveSuccessLibraryIdParsed) ? moveSuccessLibraryIdParsed : null;
        const selectedLibrary = getSuccessLibraryById(moveSuccessLibraryFolderId);
        delete state.config.moveSuccessMode;
        state.config.moveSuccessLibraryFolderId = selectedLibrary?.id ?? null;
        state.config.manualReleasePreference = document.querySelector('input[name="manualReleasePreference"]:checked')?.value === "single"
            ? "single"
            : "album";
        state.config.manualForceFingerprint = true;
        delete state.config.moveSuccess;
        delete state.config.moveSuccessPath;
        delete state.config.moveFailed;
        delete state.config.moveFailedPath;
        delete state.config.organizer;
        const gapFilling = state.config.enhancement.gapFilling;
        gapFilling.folderIds = parseFolderIdList(getValue("enhancementGapFillFolder", (gapFilling.folderIds ?? []).join(",")));
        gapFilling.forceFingerprint = document.querySelector('input[name="enhancementRecognitionMethod"]:checked')?.value === "fingerprint";
        state.config.enhancementForceFingerprint = gapFilling.forceFingerprint;
        const folderUniformity = state.config.enhancement.folderUniformity;
        folderUniformity.enabled = getChecked("enableFolderUniformityWorkflow", folderUniformity.enabled);
        folderUniformity.folderIds = parseFolderIdList(getValue("enhancementFolderUniformityFolder", (folderUniformity.folderIds ?? []).join(",")));
        folderUniformity.enforceFolderStructure = getChecked("enforceFolderStructure", folderUniformity.enforceFolderStructure);
        folderUniformity.includeSubfolders = getChecked("folderUniformityIncludeSubfolders", folderUniformity.includeSubfolders);
        folderUniformity.moveMisplacedFiles = getChecked("moveMisplacedFiles", folderUniformity.moveMisplacedFiles);
        folderUniformity.mergeIntoExistingDestinationFolders = getChecked("mergeIntoExistingDestinationFolders", folderUniformity.mergeIntoExistingDestinationFolders);
        folderUniformity.renameFilesToTemplate = getChecked("renameFilesToTemplate", folderUniformity.renameFilesToTemplate);
        folderUniformity.removeEmptyFolders = getChecked("removeEmptyFolders", folderUniformity.removeEmptyFolders);
        folderUniformity.mergeNoAudioArtistFolders = getChecked("mergeNoAudioArtistFolders", folderUniformity.mergeNoAudioArtistFolders);
        folderUniformity.reconcileOrphanArtistFolders = getChecked("reconcileOrphanArtistFolders", folderUniformity.reconcileOrphanArtistFolders);
        folderUniformity.quarantineNoAudioDirectories = getChecked("quarantineNoAudioDirectories", folderUniformity.quarantineNoAudioDirectories);
        folderUniformity.resolveSameTrackQualityConflicts = getChecked("resolveSameTrackQualityConflicts", folderUniformity.resolveSameTrackQualityConflicts);
        folderUniformity.keepBothOnUnresolvedConflicts = getChecked("keepBothOnUnresolvedConflicts", folderUniformity.keepBothOnUnresolvedConflicts);
        folderUniformity.onlyMoveWhenTagged = getChecked("folderUniformityOnlyMoveWhenTagged", folderUniformity.onlyMoveWhenTagged);
        folderUniformity.onlyReorganizeAlbumsWithFullTrackSets = getChecked("folderUniformityOnlyFullTrackSets", folderUniformity.onlyReorganizeAlbumsWithFullTrackSets);
        folderUniformity.skipCompilationFolders = getChecked("folderUniformitySkipCompilationFolders", folderUniformity.skipCompilationFolders);
        folderUniformity.skipVariousArtistsFolders = getChecked("folderUniformitySkipVariousArtistsFolders", folderUniformity.skipVariousArtistsFolders);
        folderUniformity.generateReconciliationReport = getChecked("folderUniformityGenerateReport", folderUniformity.generateReconciliationReport);
        folderUniformity.useShazamForUntaggedFiles = getChecked("folderUniformityUseShazamForUntaggedFiles", folderUniformity.useShazamForUntaggedFiles);
        folderUniformity.duplicateConflictPolicy = getValue("folderUniformityDuplicateConflictPolicy", folderUniformity.duplicateConflictPolicy || "keep_best").trim() || "keep_best";
        folderUniformity.runDedupe = getChecked("runFolderUniformityDedupe", folderUniformity.runDedupe);
        folderUniformity.useShazamForDedupe = getChecked("folderUniformityUseShazamForDedupe", folderUniformity.useShazamForDedupe);
        folderUniformity.duplicatesFolderName = getValue(
            "folderUniformityDuplicatesFolderName",
            folderUniformity.duplicatesFolderName || "%duplicates%"
        ).trim() || "%duplicates%";
        delete folderUniformity.preferredExtensions;
        delete folderUniformity.renameSpotifyArtistFolders;
    }

    function readCoverAndQualityEnhancementConfig(getChecked, getValue) {
        const coverMaintenance = state.config.enhancement.coverMaintenance;
        const sidecars = state.config.enhancement.sidecars;
        sidecars.enabled = getChecked("enableSidecarsWorkflow", sidecars.enabled);
        coverMaintenance.folderIds = parseFolderIdList(getValue("enhancementCoverFolder", (coverMaintenance.folderIds ?? []).join(",")));
        sidecars.folderIds = coverMaintenance.folderIds.slice();
        coverMaintenance.minResolution = Math.max(100, Math.min(5000, Number.parseInt(getValue("coverMinResolution", coverMaintenance.minResolution ?? 500), 10) || 500));
        coverMaintenance.upgradeLowResolutionCovers = getChecked("upgradeLowResolutionCovers", coverMaintenance.upgradeLowResolutionCovers);
        coverMaintenance.replaceMissingEmbeddedCovers = getChecked("replaceMissingCovers", coverMaintenance.replaceMissingEmbeddedCovers);
        coverMaintenance.syncExternalCovers = getChecked("syncExternalCovers", coverMaintenance.syncExternalCovers);
        coverMaintenance.queueAnimatedArtwork = getChecked("queueAnimatedArtwork", coverMaintenance.queueAnimatedArtwork);
        coverMaintenance.renameExistingAnimatedArtwork = getChecked(
            "renameExistingAnimatedArtwork",
            coverMaintenance.renameExistingAnimatedArtwork !== false);
        coverMaintenance.overwriteExistingAnimatedArtwork = getChecked(
            "overwriteExistingAnimatedArtwork",
            coverMaintenance.overwriteExistingAnimatedArtwork === true);
        coverMaintenance.removeOldAnimatedArtwork = getChecked(
            "removeOldAnimatedArtwork",
            coverMaintenance.removeOldAnimatedArtwork === true);
        coverMaintenance.useShazamForUntaggedFiles = getChecked(
            "useShazamForUntaggedCovers",
            coverMaintenance.useShazamForUntaggedFiles === true);
        coverMaintenance.workerCount = Number.parseInt(getValue("coverWorkerCount", coverMaintenance.workerCount ?? 8), 10);
        if (!Number.isFinite(coverMaintenance.workerCount)) {
            coverMaintenance.workerCount = 8;
        }
        coverMaintenance.workerCount = Math.max(1, Math.min(32, coverMaintenance.workerCount));

        const qualityChecks = state.config.enhancement.qualityChecks;
        // Quality Checks is manual-only and its target library is a per-run choice that is never
        // remembered, so the card does not write qualityChecks.folderIds from any control; the
        // request carries the chosen library's folder scope instead.
        qualityChecks.queueAtmosAlternatives = getChecked("enhancementQueueAtmosAlternatives", qualityChecks.queueAtmosAlternatives);
        // Only carried when the picker is actually showing, so one Atmos folder keeps using the
        // folder typed Atmos on the Folder tab without storing a redundant choice.
        qualityChecks.atmosDestinationFolderId = readEnhancementAtmosDestinationFolderId();
        sidecars.queueLyricsRefresh = getChecked("enhancementQueueLyricsRefresh", sidecars.queueLyricsRefresh);
        sidecars.removeLineSyncedTtml = getChecked("enhancementRemoveLineSyncedTtml", sidecars.removeLineSyncedTtml);
        sidecars.rewriteLineSyncedTtml = getChecked("enhancementRewriteLineSyncedTtml", sidecars.rewriteLineSyncedTtml);
        delete qualityChecks.queueLyricsRefresh;
        delete qualityChecks.removeLineSyncedTtml;
        delete qualityChecks.rewriteLineSyncedTtml;
        qualityChecks.queueTechnicalProfileUpgrades = getChecked("enhancementQueueTechnicalProfileUpgrades", qualityChecks.queueTechnicalProfileUpgrades);
        qualityChecks.flagDuplicates = getChecked("flagDuplicates", qualityChecks.flagDuplicates);
        qualityChecks.flagMissingTags = getChecked("flagMissingTags", qualityChecks.flagMissingTags);
        qualityChecks.flagMismatchedMetadata = getChecked("flagMismatchedMetadata", qualityChecks.flagMismatchedMetadata);
        qualityChecks.useDuplicatesFolder = qualityChecks.useDuplicatesFolder !== false;
        qualityChecks.useShazamForDedupe = getChecked("qualityChecksUseShazamForDedupe", qualityChecks.useShazamForDedupe);
        qualityChecks.duplicatesFolderName = getValue(
            "qualityChecksDuplicatesFolderName",
            qualityChecks.duplicatesFolderName || "%duplicates%"
        ).trim() || "%duplicates%";
        syncSelectedTechnicalProfilesFromUI();
        qualityChecks.technicalProfiles = normalizeTechnicalProfiles(qualityChecks.technicalProfiles);
        qualityChecks.scope = String(qualityChecks.scope || "all").toLowerCase() === "watchlist" ? "watchlist" : "all";
        qualityChecks.cooldownMinutes = parseOptionalBoundedInt(qualityChecks.cooldownMinutes, 0, 43200);
    }

    function readFinalAutoTagConfig(getChecked, getValue) {
        state.config.capitalizeGenres = getChecked("autotag-capitalize-genres", state.config.capitalizeGenres);
        state.config.custom.itunes.art_resolution = Number.parseInt(getValue("autotag-itunes-art-resolution", state.config.custom?.itunes?.art_resolution || 1000), 10) || 1000;
        state.config.custom.itunes.animated_artwork = getAnimatedArtworkValue(
            state.config.custom?.itunes?.animated_artwork ?? false
        );
        state.config.downloadTagSource = normalizeDownloadTagSource(getDownloadTagSource() || state.config.downloadTagSource || "engine");
    }

    function setEnhancementStatus(elementId, message) {
        const target = el(elementId);
        if (target) {
            target.textContent = message;
        }
    }

    function saveFolderUniformityStatusSnapshot(status) {
        if (!status || typeof status !== "object") {
            return;
        }

        const snapshot = {
            jobId: String(status.jobId || "").trim(),
            status: String(status.status || "running").trim().toLowerCase(),
            phase: String(status.phase || "").trim(),
            percentComplete: Number(status.percentComplete ?? 0),
            completedSteps: Number(status.completedSteps ?? 0),
            totalSteps: Number(status.totalSteps ?? 0),
            foldersProcessed: Number(status.foldersProcessed ?? 0),
            foldersSkipped: Number(status.foldersSkipped ?? 0),
            totalFolders: Number(status.totalFolders ?? 0),
            currentArtistFolder: String(status.currentArtistFolder || "").trim(),
            artistFoldersProcessed: Number(status.artistFoldersProcessed ?? 0),
            artistFoldersTotal: Number(status.artistFoldersTotal ?? 0),
            updatedAtUtc: new Date().toISOString()
        };

        try {
            localStorage.setItem(AUTOTAG_FOLDER_UNIFORMITY_STATUS_SNAPSHOT_KEY, JSON.stringify(snapshot));
        } catch (error) {
            console.debug("Unable to persist folder uniformity status snapshot.", error);
        }
    }

    function clearFolderUniformityStatusSnapshot() {
        try {
            localStorage.removeItem(AUTOTAG_FOLDER_UNIFORMITY_STATUS_SNAPSHOT_KEY);
        } catch (error) {
            console.debug("Unable to clear folder uniformity status snapshot.", error);
        }
    }

    function loadFolderUniformityStatusSnapshot() {
        try {
            const raw = localStorage.getItem(AUTOTAG_FOLDER_UNIFORMITY_STATUS_SNAPSHOT_KEY);
            if (!raw) {
                return null;
            }

            const parsed = JSON.parse(raw);
            if (!parsed || typeof parsed !== "object") {
                return null;
            }

            return parsed;
        } catch (error) {
            console.debug("Unable to load folder uniformity status snapshot.", error);
            return null;
        }
    }

    function restoreFolderUniformityStatusSnapshot() {
        const snapshot = loadFolderUniformityStatusSnapshot();
        if (!snapshot) {
            return false;
        }

        const message = buildFolderUniformityProgressMessage(snapshot);
        if (!String(message || "").trim()) {
            return false;
        }

        setEnhancementStatus("folderUniformityStatus", message);
        return true;
    }

    function persistFolderUniformityLastScan(summary) {
        const normalizedSummary = String(summary || "").trim();
        if (!normalizedSummary) {
            return;
        }

        const entry = {
            summary: normalizedSummary,
            completedAtUtc: new Date().toISOString()
        };

        try {
            localStorage.setItem(AUTOTAG_FOLDER_UNIFORMITY_LAST_SCAN_KEY, JSON.stringify(entry));
        } catch (error) {
            console.debug("Unable to persist folder uniformity last scan message.", error);
        }
    }

    function loadFolderUniformityLastScan() {
        try {
            const raw = localStorage.getItem(AUTOTAG_FOLDER_UNIFORMITY_LAST_SCAN_KEY);
            if (!raw) {
                return null;
            }

            const parsed = JSON.parse(raw);
            if (!parsed || typeof parsed !== "object") {
                return null;
            }

            return parsed;
        } catch (error) {
            console.debug("Unable to load folder uniformity last scan message.", error);
            return null;
        }
    }

    function clearFolderUniformityLastScanTimer() {
        if (state.folderUniformityLastScanTimer) {
            clearTimeout(state.folderUniformityLastScanTimer);
            state.folderUniformityLastScanTimer = null;
        }
    }

    function showFolderUniformityLastScanBanner() {
        if (getActiveFolderUniformityJobId()) {
            return;
        }

        const entry = loadFolderUniformityLastScan();
        if (!entry) {
            return;
        }

        const summary = String(entry.summary || "").trim();
        if (!summary) {
            return;
        }

        const completedAt = new Date(String(entry.completedAtUtc || ""));
        const completedAtLabel = Number.isNaN(completedAt.getTime())
            ? "unknown time"
            : completedAt.toLocaleString();
        const message = `Last scan: ${completedAtLabel} • ${summary}`;
        setEnhancementStatus("folderUniformityStatus", message);

        clearFolderUniformityLastScanTimer();
        state.folderUniformityLastScanTimer = setTimeout(() => {
            state.folderUniformityLastScanTimer = null;
            if (getActiveFolderUniformityJobId()) {
                return;
            }

            const target = el("folderUniformityStatus");
            if (target && String(target.textContent || "").trim() === message) {
                target.textContent = "";
            }
        }, ENHANCEMENT_LAST_SCAN_BANNER_MS);
    }

    function isEnhancementTabActive() {
        const panel = el("autotag-stage3-panel");
        return !!(panel && panel.classList.contains("active") && panel.classList.contains("show"));
    }

    function bindEnhancementTabLastScanBanner() {
        const enhancementTab = el("autotag-stage3-tab");
        if (!enhancementTab) {
            return;
        }

        enhancementTab.addEventListener("shown.bs.tab", () => {
            if (getActiveFolderUniformityJobId()) {
                clearFolderUniformityLastScanTimer();
                restoreFolderUniformityStatusSnapshot();
                void resumeFolderUniformityRunIfNeeded();
                return;
            }

            showFolderUniformityLastScanBanner();
        });
    }

    function setExternalStartStatus(message) {
        const target = el("autotag-external-start-status");
        if (target) {
            target.textContent = message || "";
            target.classList.toggle("d-none", !message);
        }
    }

    function buildFolderUniformityProgressMessage(status) {
        const phase = String(status?.phase || "Running folder uniformity...");
        const percent = Number(status?.percentComplete ?? 0);
        const completedSteps = Number(status?.completedSteps ?? 0);
        const totalSteps = Number(status?.totalSteps ?? 0);
        const folderProgress = `${Number(status?.foldersProcessed ?? 0) + Number(status?.foldersSkipped ?? 0)}/${Number(status?.totalFolders ?? 0)}`;
        const sourceFolderProcessed = Number(status?.artistFoldersProcessed ?? 0);
        const sourceFolderTotal = Number(status?.artistFoldersTotal ?? 0);
        const sourceFolder = String(status?.currentArtistFolder || "").trim();
        const planningPhase = phase.toLowerCase().includes("planning");
        const sourceProgressLabel = planningPhase ? "files" : "source folders";
        const sourceFolderProgress = sourceFolderTotal > 0
            ? ` - ${sourceProgressLabel} ${sourceFolderProcessed}/${sourceFolderTotal}`
            : "";
        const sourceFolderSuffix = sourceFolder.length > 0
            ? ` - current: ${sourceFolder}`
            : "";
        if (totalSteps > 0) {
            return `${phase} (${percent}%) - ${completedSteps}/${totalSteps} steps - ${folderProgress} folders${sourceFolderProgress}${sourceFolderSuffix}`;
        }

        return `${phase} (${percent}%) - ${folderProgress} folders${sourceFolderProgress}${sourceFolderSuffix}`;
    }

    function rememberActiveFolderUniformityJob(jobId) {
        const id = String(jobId || "").trim();
        if (!id) {
            return;
        }

        state.folderUniformityJobId = id;
        localStorage.setItem(AUTOTAG_FOLDER_UNIFORMITY_JOB_KEY, id);
    }

    function clearActiveFolderUniformityJob() {
        state.folderUniformityJobId = null;
        localStorage.removeItem(AUTOTAG_FOLDER_UNIFORMITY_JOB_KEY);
    }

    function getActiveFolderUniformityJobId() {
        const inMemory = String(state.folderUniformityJobId || "").trim();
        if (inMemory) {
            return inMemory;
        }

        return String(localStorage.getItem(AUTOTAG_FOLDER_UNIFORMITY_JOB_KEY) || "").trim();
    }

    function setFolderUniformityRunButtonDisabled(disabled) {
        const button = el("runFolderUniformity");
        if (button) {
            button.disabled = !!disabled;
        }
    }

    function findEnhancementWorkflow(job, name) {
        const workflows = job?.enhancementWorkflows || job?.EnhancementWorkflows;
        return Array.isArray(workflows)
            ? workflows.find((item) => String(item?.name || item?.Name || "").toLowerCase() === name)
            : null;
    }

    async function pollCentralEnhancementJob(jobId, statusElementId, expectedWorkflowName) {
        const id = String(jobId || "").trim();
        if (!id) {
            throw new Error("Enhancement job did not return a valid id.");
        }

        const expectedName = String(expectedWorkflowName || "").trim().toLowerCase();
        let completedWithoutWorkflowPolls = 0;
        while (true) {
            const response = await fetch(`/api/autotag/jobs/${encodeURIComponent(id)}?includeLogs=false&includeStatusHistory=false`);
            const job = await response.json().catch(() => null);
            if (!response.ok) {
                throw new Error(job?.error || job?.message || `Request failed (${response.status})`);
            }

            const status = String(job?.status || "").toLowerCase();
            const workflows = Array.isArray(job?.enhancementWorkflows) ? job.enhancementWorkflows : [];
            const workflow = workflows
                ? job.enhancementWorkflows.find((item) => String(item?.status || "").toLowerCase() === "running")
                : null;
            setEnhancementStatus(
                statusElementId,
                workflow ? `Running ${String(workflow.name || "enhancement")}...` : `Enhancement ${status || "running"}...`);
            if (!expectedName && !["queued", "running", "tagging"].includes(status)) {
                return job;
            }
            const expectedWorkflow = workflows.find((item) => String(item?.name || "").toLowerCase() === expectedName);
            const expectedStatus = String(expectedWorkflow?.status || "").toLowerCase();
            const isGapFillStage = expectedName === "tag-gap-fill"
                && String(job?.enhancementFeature || "").toLowerCase() === "tag-gap-fill";
            if (["failed", "error", "interrupted", "canceled", "blocked", "skipped"].includes(status)
                && !expectedWorkflow) {
                return job;
            }
            if (isGapFillStage && !["queued", "running", "tagging"].includes(status)) {
                return job;
            }
            if (!["queued", "running", "tagging"].includes(status)
                && expectedWorkflow
                && expectedStatus !== "running") {
                return job;
            }
            completedWithoutWorkflowPolls = status === "completed" && !expectedWorkflow
                ? completedWithoutWorkflowPolls + 1
                : 0;
            if (completedWithoutWorkflowPolls >= 10) {
                throw new Error(`Enhancement completed without running ${expectedWorkflowName}.`);
            }

            await new Promise((resolve) => setTimeout(resolve, 1500));
        }
    }

    async function fetchEnhancementEligibleFolders() {
        const response = await fetch("/api/library/folders?includeDisabled=false");
        const folders = await response.json().catch(() => null);
        if (!response.ok || !Array.isArray(folders)) {
            throw new Error(folders?.error || folders?.message || "Unable to resolve music folders for enhancement.");
        }

        return folders.filter((folder) => {
            const contentType = String(folder?.desiredQuality || "").trim().toLowerCase();
            return contentType !== "video" && contentType !== "podcast";
        });
    }

    function isAtmosDestinationFolder(folder) {
        // Folders are typed on the Folder tab by their desired quality. Same rule the server uses,
        // so the picker can never offer a folder the scanner would refuse.
        const desiredQuality = String(folder?.desiredQuality || "").trim().toLowerCase();
        return desiredQuality.includes("atmos") || desiredQuality === "5";
    }

    async function refreshEnhancementAtmosDestinationPicker() {
        const group = el("enhancementAtmosDestinationGroup");
        const select = el("enhancementAtmosDestinationFolder");
        const toggle = el("enhancementQueueAtmosAlternatives");
        if (!group || !select || !toggle) {
            return;
        }

        if (!toggle.checked) {
            group.style.display = "none";
            return;
        }

        const folders = await fetchEnhancementEligibleFolders();
        const atmosFolders = folders.filter(isAtmosDestinationFolder);
        // A single Atmos folder is unambiguous, so the server uses it and no picker is shown.
        if (atmosFolders.length <= 1) {
            group.style.display = "none";
            select.innerHTML = "";
            return;
        }

        const previous = String(select.value || "").trim();
        const stored = Number.parseInt(state.config?.enhancement?.qualityChecks?.atmosDestinationFolderId, 10);
        const preferred = previous || (Number.isFinite(stored) && stored > 0 ? String(stored) : "");
        select.innerHTML = "";
        for (const folder of atmosFolders) {
            const option = document.createElement("option");
            option.value = String(folder.id);
            option.textContent = String(folder.displayName || folder.rootPath || `Folder ${folder.id}`);
            select.appendChild(option);
        }
        if (preferred && atmosFolders.some((folder) => String(folder.id) === preferred)) {
            select.value = preferred;
        }
        group.style.display = "";
    }

    function readEnhancementAtmosDestinationFolderId() {
        const group = el("enhancementAtmosDestinationGroup");
        const select = el("enhancementAtmosDestinationFolder");
        if (!group || !select || group.style.display === "none") {
            return null;
        }
        const folderId = Number.parseInt(select.value, 10);
        return Number.isFinite(folderId) && folderId > 0 ? folderId : null;
    }

    function groupFolderIdsByProfile(folders, allowedIds) {
        const allowed = Array.isArray(allowedIds) && allowedIds.length > 0 ? new Set(allowedIds) : null;
        const groups = new Map();
        for (const folder of folders) {
            const folderId = Number(folder?.id);
            if (!Number.isFinite(folderId) || folderId <= 0) {
                continue;
            }
            if (allowed && !allowed.has(folderId)) {
                continue;
            }
            const profileKey = String(folder?.autoTagProfileId || "").trim().toLowerCase() || `__folder_${folderId}`;
            if (!groups.has(profileKey)) {
                groups.set(profileKey, []);
            }
            groups.get(profileKey).push(folderId);
        }
        return [...groups.values()];
    }

    async function collectRecentDownloadFilePaths() {
        const response = await fetch("/Activities/GetDownloadQueue");
        const payload = await response.json().catch(() => null);
        const queue = payload?.data?.queue;
        if (!queue || typeof queue !== "object") {
            return [];
        }
        return Object.values(queue)
            .filter((item) => String(item?.status || "").trim().toLowerCase() === "complete")
            .map((item) => String(item?.FilePath || "").trim())
            .filter((path) => path.length > 0);
    }

    function isPathUnderRoot(filePath, rootPath) {
        const normalizedRoot = String(rootPath || "").replace(/[\\/]+$/, "");
        if (!normalizedRoot) {
            return false;
        }
        const normalizedFile = String(filePath || "");
        return normalizedFile === normalizedRoot
            || normalizedFile.startsWith(`${normalizedRoot}/`)
            || normalizedFile.startsWith(`${normalizedRoot}\\`);
    }

    function groupRecentTargetsByProfile(folders, filePaths, allowedIds) {
        const allowed = Array.isArray(allowedIds) && allowedIds.length > 0 ? new Set(allowedIds) : null;
        const groups = new Map();
        for (const folder of folders) {
            const folderId = Number(folder?.id);
            if (!Number.isFinite(folderId) || folderId <= 0) {
                continue;
            }
            if (allowed && !allowed.has(folderId)) {
                continue;
            }
            const matches = filePaths.filter((path) => isPathUnderRoot(path, folder?.rootPath));
            if (matches.length === 0) {
                continue;
            }
            const profileKey = String(folder?.autoTagProfileId || "").trim().toLowerCase() || `__folder_${folderId}`;
            if (!groups.has(profileKey)) {
                groups.set(profileKey, { folderIds: [], targetFiles: [] });
            }
            const group = groups.get(profileKey);
            group.folderIds.push(folderId);
            for (const match of matches) {
                if (!group.targetFiles.includes(match)) {
                    group.targetFiles.push(match);
                }
            }
        }
        return [...groups.values()];
    }

    async function resolveEnhancementFolderScopes(configuredFolderIds) {
        const selected = parseFolderIdList(configuredFolderIds);
        const folders = await fetchEnhancementEligibleFolders();
        const scopes = groupFolderIdsByProfile(folders, selected);
        if (scopes.length > 0) {
            return scopes;
        }
        return selected.length > 0 ? selected.map((folderId) => [folderId]) : [];
    }

    async function postCentralEnhancementStart(feature, folderIds, groupId = null, options = null) {
        const features = [...new Set((Array.isArray(feature) ? feature : [feature])
            .map((id) => String(id || "").toLowerCase())
            .filter(Boolean))];
        const request = { scope: options?.scope || "full", features, folderIds };
        request.forceFingerprint = document.querySelector('input[name="enhancementRecognitionMethod"]:checked')?.value === "fingerprint";
        if (Array.isArray(options?.targetFiles) && options.targetFiles.length > 0) {
            request.targetFiles = options.targetFiles;
        }
        if (groupId) {
            request.groupId = groupId;
        }
        const response = await fetch("/api/autotag/enhancement/start", {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify(request)
        });
        const payload = await response.json().catch(() => null);
        if (!response.ok) {
            throw new Error(payload?.error || payload?.message || `Request failed (${response.status})`);
        }
        if (payload?.jobId) {
            localStorage.setItem("autotagJobId", String(payload.jobId));
        }
        return { payload, features };
    }

    async function startCentralEnhancementFeature(feature, folderIds, statusElementId, groupId = null, options = null) {
        const { payload, features } = await postCentralEnhancementStart(feature, folderIds, groupId, options);
        if (payload?.target && Number(payload.target.usable) > 0) {
            const requested = Number(payload.target.requested || payload.target.usable);
            const usable = Number(payload.target.usable);
            const stale = Math.max(0, requested - usable);
            const reason = String(payload.target.reason || "folder-enumeration");
            setEnhancementStatus(
                statusElementId,
                `Targeting ${usable} file${usable === 1 ? "" : "s"} (${reason}${stale > 0 ? `, ${stale} stale` : ""}).`);
        }
        const job = await pollCentralEnhancementJob(
            payload.jobId,
            statusElementId,
            features.length === 1 ? features[0] : null);
        if (job && typeof job === "object") {
            job.checksReportOnly = payload?.checksReportOnly === true;
        }
        return job;
    }

    function collectEnhancementRunSections(config) {
        const enhancement = config.enhancement;
        const sections = [];
        const gapTags = Array.isArray(config.gapFillTags) ? config.gapFillTags.length : 0;
        sections.push({
            id: "tag-gap-fill",
            label: "Gap Filling",
            folderIds: enhancement.gapFilling.folderIds,
            configured: gapTags > 0,
            automatic: gapTags > 0
        });

        const sidecars = enhancement.sidecars;
        const covers = enhancement.coverMaintenance;
        sections.push({
            id: "sidecars",
            label: "Sidecars",
            folderIds: sidecars.folderIds?.length ? sidecars.folderIds : covers.folderIds,
            configured: sidecars.queueLyricsRefresh
                || sidecars.removeLineSyncedTtml
                || sidecars.rewriteLineSyncedTtml
                || covers.upgradeLowResolutionCovers
                || covers.replaceMissingEmbeddedCovers
                || covers.syncExternalCovers
                || covers.queueAnimatedArtwork
                || covers.overwriteExistingAnimatedArtwork
                || covers.removeOldAnimatedArtwork,
            automatic: sidecars.enabled
        });

        // Quality Checks is not collected here: it is not a selectable member of a combined run,
        // so it has no run-scope tick, hint or enabled-workflows entry. Its section uses its own
        // scheduled enable plus its own "Run Selected Checks" action.
        const uniformity = enhancement.folderUniformity;
        sections.push({
            id: "folder-uniformity",
            label: "Folder Uniformity",
            folderIds: uniformity.folderIds,
            configured: uniformity.enforceFolderStructure || uniformity.runDedupe,
            automatic: uniformity.enabled
        });

        return sections;
    }

    const ENHANCEMENT_SECTION_CHECKBOX_IDS = {
        "tag-gap-fill": "runScope-tag-gap-fill",
        "sidecars": "runScope-sidecars",
        "folder-uniformity": "runScope-folder-uniformity"
    };

    function getSelectedEnhancementRunSectionIds() {
        return ENHANCEMENT_RUN_SECTION_IDS.filter(
            (id) => el(ENHANCEMENT_SECTION_CHECKBOX_IDS[id])?.checked);
    }

    function updateEnhancementRunScopeState() {
        let config;
        try {
            config = readConfigFromUI();
        } catch {
            return;
        }
        const sections = collectEnhancementRunSections(config);
        for (const section of sections) {
            const hint = el(`runScopeHint-${section.id}`);
            if (hint) {
                hint.classList.toggle("d-none", section.configured);
            }
            const box = el(ENHANCEMENT_SECTION_CHECKBOX_IDS[section.id]);
            if (box) {
                box.disabled = !section.configured;
            }
        }
        const hasSelection = getSelectedEnhancementRunSectionIds().length > 0;
        const runEnabled = el("runSelectedEnhancementSections");
        if (runEnabled) {
            runEnabled.disabled = !hasSelection;
        }
    }

    async function runEnhancementSections(sectionIds, statusElementId, button, mode = "full") {
        if (button) {
            button.disabled = true;
        }

        try {
            const config = readConfigFromUI();
            await flushProfileAutoSave();
            const sections = collectEnhancementRunSections(config)
                .filter((section) => sectionIds.includes(section.id));
            const runnable = sections.filter((section) => section.configured);
            if (runnable.length === 0) {
                throw new Error("The selected Enhancement sections have nothing configured to run.");
            }

            const featureIds = runnable.map((section) => section.id);
            const folderIds = [];
            for (const section of runnable) {
                for (const folderId of parseFolderIdList(section.folderIds)) {
                    if (!folderIds.includes(folderId)) {
                        folderIds.push(folderId);
                    }
                }
            }

            const recentOnly = mode === "recent";
            let scopes;
            if (recentOnly) {
                const filePaths = await collectRecentDownloadFilePaths();
                if (filePaths.length === 0) {
                    throw new Error("No completed downloads are available to enhance.");
                }
                const folders = await fetchEnhancementEligibleFolders();
                scopes = groupRecentTargetsByProfile(folders, filePaths, folderIds);
                if (scopes.length === 0) {
                    throw new Error("No completed downloads fall inside the selected library folders.");
                }
            } else {
                scopes = (await resolveEnhancementFolderScopes(folderIds))
                    .map((folderScope) => ({ folderIds: folderScope, targetFiles: [] }));
                if (scopes.length === 0) {
                    throw new Error("No enabled music folders are available for enhancement.");
                }
            }

            const labels = runnable.map((section) => section.label).join(", ");
            const groupId = globalThis.crypto?.randomUUID?.() || `enhancement-${Date.now()}`;
            const failures = [];
            let completedJobs = 0;
            for (let index = 0; index < scopes.length; index += 1) {
                setEnhancementStatus(
                    statusElementId,
                    `Running ${labels} (${index + 1}/${scopes.length} profile group)...`);
                try {
                    const job = await startCentralEnhancementFeature(
                        featureIds,
                        scopes[index].folderIds,
                        statusElementId,
                        groupId,
                        { scope: recentOnly ? "recent" : "full", targetFiles: scopes[index].targetFiles });
                    completedJobs += 1;
                    const jobStatus = String(job?.status || "").toLowerCase();
                    const failed = ["failed", "error", "interrupted", "canceled", "paused"].includes(jobStatus);
                    if (failed) {
                        failures.push(job?.error || `job ${jobStatus}`);
                    }
                    // A paused/interrupted scope is resumable — stop the loop instead of
                    // silently continuing with the remaining scopes, and offer Resume.
                    if (["interrupted", "paused"].includes(jobStatus)) {
                        if (window.EnhancementResume?.offerResume && job?.id) {
                            window.EnhancementResume.offerResume(job.id, job);
                        }
                        if (index + 1 < scopes.length) {
                            const remaining = scopes.length - index - 1;
                            const stopMessage = `Stopped after group ${index + 1}/${scopes.length} (${jobStatus}); ${remaining} group(s) not run.`;
                            setEnhancementStatus(statusElementId, stopMessage);
                            showToast(stopMessage, "warning");
                        }
                        break;
                    }
                } catch (error) {
                    failures.push(error?.message || String(error));
                }
            }

            if (failures.length > 0) {
                const completedNote = completedJobs > 0
                    ? ` Completed ${completedJobs} job(s) before stopping.`
                    : "";
                throw new Error(failures.join("; ") + completedNote);
            }
            const message = `Completed ${labels} across ${completedJobs} job(s).`;
            setEnhancementStatus(statusElementId, message);
            showToast(message, "success");
        } catch (error) {
            const message = `Enhancement run failed: ${error?.message || error}`;
            setEnhancementStatus(statusElementId, message);
            showToast(message, "error");
        } finally {
            if (button) {
                button.disabled = false;
            }
            updateEnhancementRunScopeState();
        }
    }

    /// The hint needs the whole download queue (over 100 KB), which is pointless
    /// until the user actually looks at the recent-run button.
    function bindRecentDownloadTargetHint() {
        const button = el("runSelectedEnhancementSectionsRecent");
        if (!button || button.dataset.recentHintBound === "true") {
            return;
        }
        button.dataset.recentHintBound = "true";
        const load = () => {
            delete button.dataset.recentHintBound;
            void refreshRecentDownloadTargetHint();
        };
        button.addEventListener("pointerenter", load, { once: true });
        button.addEventListener("focus", load, { once: true });
    }

    async function refreshRecentDownloadTargetHint() {
        const button = el("runSelectedEnhancementSectionsRecent");
        if (!button) {
            return;
        }
        try {
            const filePaths = await collectRecentDownloadFilePaths();
            const label = filePaths.length === 0
                ? "No completed downloads are available to enhance."
                : `Runs Gap Filling and Sidecars on ${filePaths.length} completed download${filePaths.length === 1 ? "" : "s"}.`;
            button.setAttribute("title", label);
            button.setAttribute("aria-label", label);
        } catch {
            button.removeAttribute("title");
        }
    }

    async function runSelectedEnhancementSections() {
        const selected = getSelectedEnhancementRunSectionIds();
        if (selected.length === 0) {
            setEnhancementStatus("enhancementRunAllStatus", "Select at least one Enhancement section to run.");
            return;
        }
        await runEnhancementSections(
            selected,
            "enhancementRunAllStatus",
            el("runSelectedEnhancementSections"),
            "full");
    }

    async function runSelectedEnhancementSectionsOnRecentDownloads() {
        await runEnhancementSections(
            ["tag-gap-fill", "sidecars"],
            "sidecarsStatus",
            el("runSelectedEnhancementSectionsRecent"),
            "recent");
    }

    async function resumeFolderUniformityRunIfNeeded() {
        if (state.folderUniformityResumeInFlight) {
            return;
        }

        state.folderUniformityResumeInFlight = true;
        const jobId = getActiveFolderUniformityJobId();
        if (!jobId) {
            state.folderUniformityResumeInFlight = false;
            return;
        }

        try {
            const response = await fetch(`/api/autotag/jobs/${encodeURIComponent(jobId)}?includeLogs=false&includeStatusHistory=false`);
            if (!response.ok) {
                if (response.status === 404) {
                    clearActiveFolderUniformityJob();
                    clearFolderUniformityStatusSnapshot();
                    if (isEnhancementTabActive()) {
                        showFolderUniformityLastScanBanner();
                    }
                }
                return;
            }

            const status = await response.json();
            const workflow = findEnhancementWorkflow(status, "folder-uniformity");
            const runStatus = String(status?.status || "").toLowerCase();
            const workflowStatus = String(workflow?.status || "").toLowerCase();
            if (workflow && workflowStatus !== "running") {
                clearActiveFolderUniformityJob();
                const message = workflow?.message || status?.error || "Folder uniformity completed.";
                setEnhancementStatus("folderUniformityStatus", message);
                setFolderUniformityRunButtonDisabled(false);
                return;
            }

            rememberActiveFolderUniformityJob(jobId);
            clearFolderUniformityLastScanTimer();
            setEnhancementStatus("folderUniformityStatus", `Enhancement ${runStatus || "running"}...`);
            setFolderUniformityRunButtonDisabled(true);
            const payload = await pollCentralEnhancementJob(jobId, "folderUniformityStatus", "folder-uniformity");
            const completedWorkflow = findEnhancementWorkflow(payload, "folder-uniformity");
            setEnhancementStatus(
                "folderUniformityStatus",
                completedWorkflow?.message || payload?.error || "Folder uniformity completed.");
            clearActiveFolderUniformityJob();
        } catch (error) {
            // Keep the active job id so monitoring can resume on next focus/page load.
            console.debug("Folder uniformity monitoring failed.", error);
        } finally {
            setFolderUniformityRunButtonDisabled(false);
            state.folderUniformityResumeInFlight = false;
        }
    }

    async function runFolderUniformity() {
        const button = el("runFolderUniformity");
        if (button) {
            button.disabled = true;
        }

        try {
            const config = readConfigFromUI();
            await flushProfileAutoSave();
            const options = config.enhancement.folderUniformity;
            setEnhancementStatus("folderUniformityStatus", "Starting folder uniformity run...");
            clearFolderUniformityLastScanTimer();
            saveFolderUniformityStatusSnapshot({
                jobId: getActiveFolderUniformityJobId(),
                status: "running",
                phase: "Starting folder uniformity run...",
                percentComplete: 0,
                completedSteps: 0,
                totalSteps: 0,
                foldersProcessed: 0,
                foldersSkipped: 0,
                totalFolders: 0
            });
            const scopes = await resolveEnhancementFolderScopes(options.folderIds);
            if (scopes.length === 0) {
                throw new Error("No enabled music folders are available for enhancement.");
            }
            let message = "Folder uniformity completed.";
            for (let index = 0; index < scopes.length; index += 1) {
                setEnhancementStatus("folderUniformityStatus", `Processing music folder ${index + 1}/${scopes.length}...`);
                const payload = await startCentralEnhancementFeature("folder-uniformity", scopes[index], "folderUniformityStatus");
                const workflow = findEnhancementWorkflow(payload, "folder-uniformity");
                const failed = ["failed", "error", "interrupted", "canceled"].includes(String(payload?.status || "").toLowerCase())
                    || String(workflow?.status || "").toLowerCase() === "failed";
                if (failed) {
                    throw new Error(workflow?.message || payload?.error || `Folder ${index + 1} failed.`);
                }
                message = `Folder uniformity completed for ${index + 1}/${scopes.length} music folders.`;
            }
            persistFolderUniformityLastScan(message);
            setEnhancementStatus("folderUniformityStatus", message);
            showToast(message, "success");
            clearActiveFolderUniformityJob();
        } catch (error) {
            const message = `Folder uniformity failed: ${error?.message || error}`;
            setEnhancementStatus("folderUniformityStatus", message);
            clearFolderUniformityStatusSnapshot();
            showToast(message, "error");
        } finally {
            const activeJobId = getActiveFolderUniformityJobId();
            if (!activeJobId) {
                clearActiveFolderUniformityJob();
            }
            if (button) {
                button.disabled = false;
            }
        }
    }

    async function runEnhancementQualityChecks() {
        const button = el("runEnhancementQualityChecks");
        if (button) {
            button.disabled = true;
        }

        try {
            readConfigFromUI();
            await flushProfileAutoSave();
            const features = ["quality-checks"];
            const librarySelect = el("enhancementQualityLibrary");
            const selectedLibraryKey = librarySelect ? String(librarySelect.value || "") : "";
            const folders = state.libraryFolders.length > 0
                ? state.libraryFolders
                : await fetchEnhancementEligibleFolders();

            // One request. A chosen library sends that library's folders; "all libraries" sends an
            // empty scope and the server walks the libraries one at a time (hold/release the
            // pipeline lock per library) and continues after a failed library.
            let folderIds = [];
            if (selectedLibraryKey) {
                const scopes = resolveQualityChecksLibraryScopes(folders, selectedLibraryKey);
                if (scopes.length === 0) {
                    throw new Error("No enabled music folders are available for enhancement.");
                }
                folderIds = scopes[0].folderIds;
            } else if (folders.length === 0) {
                throw new Error("No enabled music folders are available for enhancement.");
            }

            setEnhancementStatus("enhancementQualityChecksStatus", "Starting quality checks...");
            const { payload } = await postCentralEnhancementStart(features, folderIds);
            if (payload?.qualityChecksQueue === true) {
                // section 11: warn about report-only libraries before the first one starts.
                warnAboutReportOnlyLibraries(payload?.libraries);
                const snapshot = await pollQualityChecksQueue(payload.jobId, "enhancementQualityChecksStatus");
                reportQualityChecksQueueResult(snapshot);
                return;
            }

            const job = await pollCentralEnhancementJob(payload.jobId, "enhancementQualityChecksStatus", "quality-checks");
            const workflow = findEnhancementWorkflow(job, "quality-checks");
            const failed = ["failed", "error", "interrupted", "canceled"].includes(String(job?.status || "").toLowerCase())
                || String(workflow?.status || "").toLowerCase() === "failed";
            if (failed) {
                throw new Error(workflow?.message || job?.error || "quality checks failed");
            }

            if (payload?.checksReportOnly === true) {
                const warning = "This profile has gap filling, sidecars and folder tidy-up all off, so files are only reported on, not repaired.";
                setEnhancementStatus("enhancementQualityChecksStatus", warning);
                showToast(warning, "warning");
            }

            const libraryName = librarySelect?.selectedOptions?.[0]?.textContent || "the library";
            const message = `Quality checks completed for ${libraryName}. ${describeQualityCheckStageCounts({ libraryName }, job)}`;
            setEnhancementStatus("enhancementQualityChecksStatus", message);
            showToast(message, "success");
        } catch (error) {
            const message = `Enhancement quality checks failed: ${error?.message || error}`;
            setEnhancementStatus("enhancementQualityChecksStatus", message);
            showToast(message, "error");
        } finally {
            if (button) {
                button.disabled = false;
            }
        }
    }

    // A report-only profile has gap filling, sidecars and folder tidy-up all off, so files are
    // listed but never repaired. The queue knows this per library before it starts.
    function warnAboutReportOnlyLibraries(libraries) {
        if (!Array.isArray(libraries)) {
            return;
        }

        const flagged = libraries.filter((item) => item?.checksReportOnly === true);
        if (flagged.length === 0) {
            return;
        }

        const names = flagged.map((item) => item?.libraryName || "Library").join(", ");
        const warning = flagged.length === 1
            ? `${names}: this profile has gap filling, sidecars and folder tidy-up all off, so files are only reported on, not repaired.`
            : `${flagged.length} libraries (${names}) have gap filling, sidecars and folder tidy-up all off, so their files are only reported on, not repaired.`;
        setEnhancementStatus("enhancementQualityChecksStatus", warning);
        showToast(warning, "warning");
    }

    // Polls the server-side Quality Checks queue: "all libraries" is one request, and the server
    // reports which library is running and how each finished.
    async function pollQualityChecksQueue(queueId, statusElementId) {
        const id = String(queueId || "").trim();
        if (!id) {
            throw new Error("Quality checks queue did not return a valid id.");
        }

        while (true) {
            const response = await fetch(`/api/autotag/enhancement/quality-checks/queue/${encodeURIComponent(id)}`);
            const snapshot = await response.json().catch(() => null);
            if (!response.ok) {
                throw new Error(snapshot?.error || snapshot?.message || `Request failed (${response.status})`);
            }

            const total = Number(snapshot?.total || 0);
            const index = Math.max(0, Number(snapshot?.currentIndex || 0));
            const status = String(snapshot?.status || "").toLowerCase();
            const libraries = Array.isArray(snapshot?.libraries) ? snapshot.libraries : [];
            const current = libraries[index];
            const name = String(snapshot?.currentLibraryName || current?.libraryName || "");
            const reportOnly = current?.checksReportOnly === true ? " (report only)" : "";
            setEnhancementStatus(
                statusElementId,
                `Library ${Math.min(index + 1, total)}/${total}: ${name}${reportOnly} — ${status}...`);

            if (!["queued", "running", "tagging"].includes(status)) {
                return snapshot;
            }

            await new Promise((resolve) => setTimeout(resolve, 1500));
        }
    }

    function reportQualityChecksQueueResult(snapshot) {
        const libraries = Array.isArray(snapshot?.libraries) ? snapshot.libraries : [];
        const total = Number(snapshot?.total || libraries.length);
        const completed = Number(snapshot?.completedCount || 0);
        const failures = libraries.filter((item) => String(item?.status || "").toLowerCase() === "failed");
        if (failures.length > 0) {
            const details = failures
                .map((item) => `${item?.libraryName || "Library"}: ${item?.error || "quality checks failed"}`)
                .join(" ");
            const message = `Quality checks finished: ${completed}/${total} libraries completed. ${details}`;
            setEnhancementStatus("enhancementQualityChecksStatus", message);
            showToast(message, "error");
            return;
        }

        const summaries = libraries
            .filter((item) => String(item?.status || "").toLowerCase() === "completed")
            .map(describeQualityChecksLibraryResult);
        const message = total === 1
            ? `Quality checks completed for ${libraries[0]?.libraryName || "the library"}. ${summaries[0] || ""}`
            : `Quality checks completed for ${total} libraries. ${summaries.join(" ")}`;
        setEnhancementStatus("enhancementQualityChecksStatus", message);
        showToast(message, "success");
    }

    function describeQualityChecksLibraryResult(result) {
        const found = Number(result?.foundCount ?? 0);
        const gapFilled = Number(result?.gapFilledCount ?? 0);
        const sidecarred = Number(result?.sidecarredCount ?? 0);
        const tidied = Number(result?.tidiedCount ?? 0);
        return `${result?.libraryName || "Library"}: found ${found}, gap-filled ${gapFilled}, sidecars ${sidecarred}, tidied ${tidied}.`;
    }

    // Per-stage counts reported by the job: found / gap-filled / sidecarred / tidied.
    function describeQualityCheckStageCounts(scope, job) {
        const found = Number(job?.enhancementFoundCount ?? 0);
        const gapFilled = Number(job?.enhancementGapFilledCount ?? 0);
        const sidecarred = Number(job?.enhancementSidecarredCount ?? 0);
        const tidied = Number(job?.enhancementTidiedCount ?? 0);
        return `${scope.libraryName}: found ${found}, gap-filled ${gapFilled}, sidecars ${sidecarred}, tidied ${tidied}.`;
    }

    async function runEnhancementGapFilling() {
        const button = el("runEnhancementGapFilling");
        if (button) {
            button.disabled = true;
        }

        try {
            const config = readConfigFromUI();
            await flushProfileAutoSave();
            if (!Array.isArray(config.gapFillTags) || config.gapFillTags.length === 0) {
                throw new Error("Select at least one Gap Filling tag before starting the run.");
            }
            const scopes = await resolveEnhancementFolderScopes(config.enhancement.gapFilling.folderIds);
            if (scopes.length === 0) {
                throw new Error("No enabled music folders are available for enhancement.");
            }

            for (let index = 0; index < scopes.length; index += 1) {
                setEnhancementStatus("enhancementGapFillingStatus", `Processing music folder ${index + 1}/${scopes.length}...`);
                const job = await startCentralEnhancementFeature("tag-gap-fill", scopes[index], "enhancementGapFillingStatus");
                const failed = ["failed", "error", "interrupted", "canceled"].includes(String(job?.status || "").toLowerCase());
                if (failed) {
                    throw new Error(job?.error || `Folder ${index + 1} failed.`);
                }
            }

            const message = `Gap Filling completed for ${scopes.length} music folders.`;
            setEnhancementStatus("enhancementGapFillingStatus", message);
            showToast(message, "success");
        } catch (error) {
            const message = `Gap Filling failed: ${error?.message || error}`;
            setEnhancementStatus("enhancementGapFillingStatus", message);
            showToast(message, "error");
        } finally {
            if (button) {
                button.disabled = false;
            }
        }
    }

    async function runSidecars() {
        const button = el("runSidecars");
        if (button) {
            button.disabled = true;
        }

        try {
            const config = readConfigFromUI();
            await flushProfileAutoSave();
            const lyrics = config.enhancement.sidecars;
            const covers = config.enhancement.coverMaintenance;
            const lyricsOn = lyrics.queueLyricsRefresh
                || lyrics.removeLineSyncedTtml
                || lyrics.rewriteLineSyncedTtml;
            const coversOn = covers.upgradeLowResolutionCovers
                || covers.replaceMissingEmbeddedCovers
                || covers.syncExternalCovers
                || covers.queueAnimatedArtwork
                || covers.overwriteExistingAnimatedArtwork
                || covers.removeOldAnimatedArtwork;
            if (!lyricsOn && !coversOn) {
                throw new Error("Enable at least one Sidecars action before starting the run.");
            }
            const features = ["sidecars"];
            const folderIds = [];
            for (const folderId of parseFolderIdList(lyrics.folderIds?.length ? lyrics.folderIds : covers.folderIds)) {
                if (!folderIds.includes(folderId)) {
                    folderIds.push(folderId);
                }
            }
            const scopes = await resolveEnhancementFolderScopes(folderIds);
            if (scopes.length === 0) {
                throw new Error("No enabled music folders are available for enhancement.");
            }
            for (let index = 0; index < scopes.length; index += 1) {
                setEnhancementStatus("sidecarsStatus", `Processing music folder ${index + 1}/${scopes.length}...`);
                const job = await startCentralEnhancementFeature(features, scopes[index], "sidecarsStatus");
                const workflow = findEnhancementWorkflow(job, "sidecars");
                const failed = ["failed", "error", "interrupted", "canceled"].includes(String(job?.status || "").toLowerCase())
                    || String(workflow?.status || "").toLowerCase() === "failed";
                if (failed) {
                    throw new Error(workflow?.message || job?.error || `Folder ${index + 1} failed.`);
                }
            }

            const message = `Sidecars completed for ${scopes.length} music folders.`;
            setEnhancementStatus("sidecarsStatus", message);
            showToast(message, "success");
        } catch (error) {
            const message = `Sidecars failed: ${error?.message || error}`;
            setEnhancementStatus("sidecarsStatus", message);
            showToast(message, "error");
        } finally {
            if (button) {
                button.disabled = false;
            }
        }
    }

    function readFolderStructureFromUI() {
        return {
            createPlaylistFolder: el("createPlaylistFolder")?.checked ?? false,
            playlistNameTemplate: el("playlistNameTemplate")?.value.trim() || "%playlist%",
            createArtistFolder: el("createArtistFolder")?.checked ?? false,
            artistNameTemplate: el("artistNameTemplate")?.value.trim() || "%artist%",
            createAlbumFolder: el("createAlbumFolder")?.checked ?? false,
            albumNameTemplate: el("albumNameTemplate")?.value.trim() || "%album%",
            createCDFolder: el("createCDFolder")?.checked ?? false,
            createStructurePlaylist: el("createStructurePlaylist")?.checked ?? false,
            createSingleFolder: el("createSingleFolder")?.checked ?? false,
            illegalCharacterReplacer: el("illegalCharacterReplacer")?.value ?? "_"
        };
    }

    function applyFolderStructureToUI(folderStructure) {
        const data = folderStructure || {};
        if (el("createPlaylistFolder")) {
            el("createPlaylistFolder").checked = !!data.createPlaylistFolder;
        }
        if (el("playlistNameTemplate")) {
            el("playlistNameTemplate").value = data.playlistNameTemplate || "%playlist%";
        }
        if (el("createArtistFolder")) {
            el("createArtistFolder").checked = data.createArtistFolder !== false;
        }
        if (el("artistNameTemplate")) {
            el("artistNameTemplate").value = data.artistNameTemplate || "%artist%";
        }
        if (el("createAlbumFolder")) {
            el("createAlbumFolder").checked = data.createAlbumFolder !== false;
        }
        if (el("albumNameTemplate")) {
            el("albumNameTemplate").value = data.albumNameTemplate || "%album%";
        }
        if (el("createCDFolder")) {
            el("createCDFolder").checked = !!data.createCDFolder;
        }
        if (el("createStructurePlaylist")) {
            el("createStructurePlaylist").checked = !!data.createStructurePlaylist;
        }
        if (el("createSingleFolder")) {
            el("createSingleFolder").checked = !!data.createSingleFolder;
        }
        if (el("illegalCharacterReplacer")) {
            el("illegalCharacterReplacer").value = data.illegalCharacterReplacer || "_";
        }
        updateFolderStructureVisibility();
        renderFolderStructurePreview();
    }

    function updateFolderStructureVisibility() {
        const playlistGroup = el("playlistNameGroup");
        const artistGroup = el("artistNameGroup");
        const albumGroup = el("albumNameGroup");
        if (playlistGroup && el("createPlaylistFolder")) {
            playlistGroup.style.display = el("createPlaylistFolder").checked ? "block" : "none";
        }
        if (artistGroup && el("createArtistFolder")) {
            artistGroup.style.display = el("createArtistFolder").checked ? "block" : "none";
        }
        if (albumGroup && el("createAlbumFolder")) {
            albumGroup.style.display = el("createAlbumFolder").checked ? "block" : "none";
        }
        renderFolderStructurePreview();
    }

    function renderTemplatePreview(template, fallback) {
        const rawTemplate = String(template || fallback || "").trim() || String(fallback || "");
        const illegalCharacterReplacer = (el("illegalCharacterReplacer")?.value || "_").charAt(0) || "_";
        const interpolated = rawTemplate.replaceAll(/%(\w+)%/g, (_, token) => {
            const key = String(token || "").toLowerCase();
            return FOLDER_PREVIEW_SAMPLES[key] ?? token;
        });
        return interpolated.replaceAll(/[\\/:*?"<>|]/g, illegalCharacterReplacer);
    }

    function appendFolderPreviewLine(tree, text, indent, isFile = false) {
        const line = document.createElement("div");
        line.className = "folder-preview-line";
        if (indent > 0 && indent <= 3) {
            line.classList.add(`indent-${indent}`);
        } else if (indent > 3) {
            line.style.paddingLeft = `${indent * 24}px`;
        }

        const icon = document.createElement("i");
        icon.className = isFile ? "fas fa-file-audio text-info" : "fas fa-folder text-warning";
        line.appendChild(icon);

        const value = document.createElement("span");
        value.textContent = text;
        line.appendChild(value);

        tree.appendChild(line);
    }

    function appendAlbumPathPreview(tree, options) {
        let albumIndent = 1;
        if (options.createArtistFolder) {
            appendFolderPreviewLine(tree, options.artistName, albumIndent++, false);
        }
        if (options.createAlbumFolder) {
            appendFolderPreviewLine(tree, options.albumName, albumIndent++, false);
        }
        if (options.createCDFolder) {
            appendFolderPreviewLine(tree, "CD1", albumIndent++, false);
        }
        appendFolderPreviewLine(tree, options.albumTrackName, albumIndent, true);
    }

    function appendPlaylistPathPreview(tree, options) {
        if (!options.createPlaylistFolder) {
            return;
        }

        appendFolderPreviewLine(tree, options.playlistName, 1, false);
        let playlistIndent = 2;
        if (options.createStructurePlaylist) {
            if (options.createArtistFolder) {
                appendFolderPreviewLine(tree, options.artistName, playlistIndent++, false);
            }
            if (options.createAlbumFolder) {
                appendFolderPreviewLine(tree, options.albumName, playlistIndent++, false);
            }
            if (options.createCDFolder) {
                appendFolderPreviewLine(tree, "CD1", playlistIndent++, false);
            }
        }
        appendFolderPreviewLine(tree, options.playlistTrackName, playlistIndent, true);
    }

    function appendSinglePathPreview(tree, options) {
        if (!options.createSingleFolder) {
            return;
        }

        appendFolderPreviewLine(tree, "Singles", 1, false);
        let singleIndent = 2;
        if (options.createArtistFolder) {
            appendFolderPreviewLine(tree, options.artistName, singleIndent++, false);
        }
        appendFolderPreviewLine(tree, options.defaultTrackName, singleIndent, true);
    }

    function renderFolderStructurePreview() {
        const tree = el("folderPreviewTree");
        if (!tree) {
            return;
        }

        tree.innerHTML = "";
        appendFolderPreviewLine(tree, "Library", 0, false);

        const previewOptions = {
            createArtistFolder: el("createArtistFolder")?.checked ?? true,
            createAlbumFolder: el("createAlbumFolder")?.checked ?? true,
            createPlaylistFolder: el("createPlaylistFolder")?.checked ?? false,
            createStructurePlaylist: el("createStructurePlaylist")?.checked ?? false,
            createCDFolder: el("createCDFolder")?.checked ?? false,
            createSingleFolder: el("createSingleFolder")?.checked ?? false,
            artistName: renderTemplatePreview(el("artistNameTemplate")?.value, "%artist%"),
            albumName: renderTemplatePreview(el("albumNameTemplate")?.value, "%album%"),
            playlistName: renderTemplatePreview(el("playlistNameTemplate")?.value, "%playlist%"),
            defaultTrackName: `${renderTemplatePreview(el("autotag-trackname-template")?.value, "%artist% - %title%")}.flac`,
            albumTrackName: `${renderTemplatePreview(el("autotag-trackname-template")?.value, "%artist% - %title%")}.flac`,
            playlistTrackName: `${renderTemplatePreview(el("autotag-trackname-template")?.value, "%artist% - %title%")}.flac`
        };

        appendAlbumPathPreview(tree, previewOptions);
        appendPlaylistPathPreview(tree, previewOptions);
        appendSinglePathPreview(tree, previewOptions);
    }

    function getCheckedTags(name) {
        return Array.from(document.querySelectorAll(`input[name="${name}"]:checked`))
            .map((input) => input.dataset.tag)
            .filter(Boolean);
    }

    function syncFallbackSourceControls() {
        const lyricsFallbackEnabled = el("lyricsFallbackEnabled")?.checked === true;
        const lyricsFallbackOrderGroup = el("lyricsFallbackOrderGroup");
        if (lyricsFallbackOrderGroup) {
            lyricsFallbackOrderGroup.style.display = lyricsFallbackEnabled ? "block" : "none";
        }
        const lyricsDefaultSource = el("lyricsDefaultSource");
        if (lyricsDefaultSource) {
            const hasAvailableLyricsSource = lyricsDefaultSource.dataset.hasAvailableSources !== "0";
            lyricsDefaultSource.disabled = lyricsFallbackEnabled || !hasAvailableLyricsSource;
        }

        const artworkFallbackEnabled = el("artworkFallbackEnabled")?.checked === true;
        const artworkFallbackOrderGroup = el("artworkFallbackOrderGroup");
        if (artworkFallbackOrderGroup) {
            artworkFallbackOrderGroup.style.display = artworkFallbackEnabled ? "block" : "none";
        }
        const artworkDefaultSourceGroup = el("artworkDefaultSourceGroup");
        if (artworkDefaultSourceGroup) {
            artworkDefaultSourceGroup.classList.toggle("source-priority-default-compact", !artworkFallbackEnabled);
        }
        const artworkDefaultSource = el("artworkDefaultSource");
        if (artworkDefaultSource) {
            const hasAvailableArtworkSource = artworkDefaultSource.dataset.hasAvailableSources !== "0";
            artworkDefaultSource.disabled = artworkFallbackEnabled || !hasAvailableArtworkSource;
        }

        const artistArtworkFallbackEnabled = el("artistArtworkFallbackEnabled")?.checked === true;
        const artistArtworkFallbackOrderGroup = el("artistArtworkFallbackOrderGroup");
        if (artistArtworkFallbackOrderGroup) {
            artistArtworkFallbackOrderGroup.style.display = artistArtworkFallbackEnabled ? "block" : "none";
        }
        const artistArtworkDefaultSourceGroup = el("artistArtworkDefaultSourceGroup");
        if (artistArtworkDefaultSourceGroup) {
            artistArtworkDefaultSourceGroup.classList.toggle("source-priority-default-compact", !artistArtworkFallbackEnabled);
        }
        const artistArtworkDefaultSource = el("artistArtworkDefaultSource");
        if (artistArtworkDefaultSource) {
            const hasAvailableArtistArtworkSource = artistArtworkDefaultSource.dataset.hasAvailableSources !== "0";
            artistArtworkDefaultSource.disabled = artistArtworkFallbackEnabled || !hasAvailableArtistArtworkSource;
        }
    }

    function updateToggleGroupVisibility(groupId, toggleId, options = {}) {
        const group = el(groupId);
        const toggle = el(toggleId);
        const enabled = toggle?.checked === true;
        if (group && toggle) {
            group.style.display = enabled ? (options.enabledDisplay || "block") : "none";
        }

        const input = options.inputId ? el(options.inputId) : null;
        if (input) {
            input.disabled = !enabled;
        }

        return enabled;
    }

    function updateConditionalSections() {
        const overwriteTags = el("autotag-overwrite-tags-group");
        const overwrite = el("autotag-overwrite");
        if (overwriteTags && overwrite) {
            overwriteTags.style.display = overwrite.checked ? "none" : "block";
        }

        const stylesGroup = el("autotag-styles-custom-group");
        const moodGroup = el("autotag-mood-custom-group");
        const stylesSelect = el("autotag-styles-options");
        if (stylesGroup && stylesSelect) {
            stylesGroup.style.display = stylesSelect.value === "customTag" ? "block" : "none";
        }
        if (moodGroup && stylesSelect) {
            moodGroup.style.display = stylesSelect.value === "moodCustomTag" ? "block" : "none";
        }

        syncFallbackSourceControls();
        syncMultiArtistHandlingState();
        syncMatchingSettingsState();
        void refreshEnhancementAtmosDestinationPicker();
    }

    function syncMultiArtistHandlingState() {
        const singleAlbumArtist = el("singleAlbumArtist");
        const useMainArtistFolders = singleAlbumArtist ? singleAlbumArtist.checked !== false : true;
        const dependentGroup = el("autotag-multi-artist-dependent");
        const dependentFieldIds = ["multiArtistSeparator", "albumVariousArtists", "removeDuplicateArtists"];

        dependentFieldIds.forEach((fieldId) => {
            const field = el(fieldId);
            if (!field) {
                return;
            }
            field.disabled = useMainArtistFolders;
        });

        if (dependentGroup) {
            dependentGroup.classList.toggle("autotag-disabled-group", useMainArtistFolders);
        }
    }

    function syncMatchingSettingsState() {
        const matchDuration = el("autotag-match-duration");
        const maxDurationInput = el("autotag-max-duration-difference");
        const maxDurationGroup = el("autotag-max-duration-group");
        const isEnabled = matchDuration ? matchDuration.checked === true : false;

        if (maxDurationInput) {
            maxDurationInput.disabled = !isEnabled;
        }
        if (maxDurationGroup) {
            maxDurationGroup.classList.toggle("autotag-disabled-group", !isEnabled);
        }
    }

    function setupProviderOrderControl(options) {
        const dropdown = document.getElementById(options.dropdownId);
        const trigger = document.getElementById(options.triggerId);
        const menu = document.getElementById(options.menuId);
        const list = document.getElementById(options.listId);
        const input = document.getElementById(options.inputId);
        const sourceToggles = options.sourceToggleContainerId
            ? document.getElementById(options.sourceToggleContainerId)
            : null;

        if (!dropdown || !trigger || !menu || !list || !input) {
            return;
        }

        const allowedOrder = Array.isArray(options.allowedOrder) && options.allowedOrder.length > 0
            ? options.allowedOrder
            : [];
        const itemClassName = options.itemClassName || 'provider-order-item';
        const noSourcesText = options.noSourcesText || 'No enabled sources';
        const handleIconName = options.handleIconName || 'drag_indicator';
        const capabilityType = options.capabilityType || 'artwork';
        const labelMap = options.labelMap || {};
        const getLabel = typeof options.getLabel === 'function'
            ? options.getLabel
            : (value) => labelMap[value] || getSourceLabel(value);
        const syncDefaultSource = typeof options.syncDefaultSource === 'function'
            ? options.syncDefaultSource
            : null;

        trigger.addEventListener('click', (event) => {
            event.stopPropagation();
            menu.classList.toggle('show');
        });
        menu.addEventListener('click', (event) => event.stopPropagation());
        document.addEventListener('click', () => menu.classList.remove('show'));

        const createOrderItem = (value) => {
            const item = document.createElement('li');
            item.className = itemClassName;
            item.draggable = true;
            item.dataset.value = value;

            const label = document.createElement('span');
            label.textContent = getLabel(value);
            item.appendChild(label);

            const handle = document.createElement('span');
            handle.className = 'material-icons drag-handle';
            if (options.setHandleAriaHidden) {
                handle.setAttribute('aria-hidden', 'true');
            }
            handle.textContent = handleIconName;
            item.appendChild(handle);

            return item;
        };

        const getOrder = () => Array.from(list.querySelectorAll(`.${itemClassName}`))
            .map((item) => item.dataset.value || '')
            .filter((value) => allowedOrder.includes(value));

        const resolveAvailableOrder = () => getAvailableFallbackProviders(capabilityType, allowedOrder);
        const syncToggleChecks = (order) => {
            if (!sourceToggles) {
                return;
            }

            const selected = new Set(order);
            const availableSet = new Set(resolveAvailableOrder());
            const hasAvailabilityFilter = Array.isArray(state.platforms) && state.platforms.length > 0;
            sourceToggles.querySelectorAll('input[type="checkbox"][data-value]').forEach((checkbox) => {
                const value = checkbox.dataset.value || '';
                const available = !hasAvailabilityFilter || availableSet.has(value);
                checkbox.disabled = !available;
                if (checkbox.parentElement) {
                    checkbox.parentElement.style.display = available ? '' : 'none';
                }
                checkbox.checked = available && selected.has(value);
            });
        };

        const applyEmptyState = (availableOrder) => {
            list.innerHTML = '';
            input.value = '';
            trigger.textContent = noSourcesText;
            syncDefaultSource?.(availableOrder, input.value);
            syncToggleChecks([]);
        };

        const ensureSourceToggleOptions = () => {
            if (!sourceToggles) {
                return;
            }

            sourceToggles.innerHTML = '';
            allowedOrder.forEach((provider) => {
                const label = document.createElement('label');
                label.className = 'fallback-source-toggle';
                const checkbox = document.createElement('input');
                checkbox.type = 'checkbox';
                checkbox.dataset.value = provider;
                label.appendChild(checkbox);
                label.append(` ${getLabel(provider)}`);
                sourceToggles.appendChild(label);
            });
        };

        const updateValue = () => {
            const availableOrder = resolveAvailableOrder();
            const availableSet = new Set(availableOrder);
            const hasAvailabilityFilter = Array.isArray(state.platforms) && state.platforms.length > 0;

            if (hasAvailabilityFilter && availableOrder.length === 0) {
                applyEmptyState(availableOrder);
                return;
            }

            let order = getOrder().filter((value) => !hasAvailabilityFilter || availableSet.has(value));
            if (order.length === 0) {
                if (availableOrder.length > 0) {
                    order = [availableOrder[0]];
                } else if (allowedOrder.length > 0) {
                    order = [allowedOrder[0]];
                }
                list.innerHTML = '';
                if (order[0]) {
                    list.appendChild(createOrderItem(order[0]));
                }
            }

            input.value = order.join(',');
            trigger.textContent = order.map((value) => getLabel(value)).join(' → ');
            syncDefaultSource?.(availableOrder, input.value);
            syncToggleChecks(order);
        };

        let dragged = null;

        list.addEventListener('dragstart', (event) => {
            const target = event.target.closest(`.${itemClassName}`);
            if (!target) {
                return;
            }
            dragged = target;
            event.dataTransfer?.setData('text/plain', target.dataset.value || '');
            event.dataTransfer?.setDragImage(target, 10, 10);
            target.classList.add('dragging');
        });

        list.addEventListener('dragend', () => {
            if (dragged) {
                dragged.classList.remove('dragging');
                dragged = null;
            }
            updateValue();
        });

        list.addEventListener('dragover', (event) => {
            event.preventDefault();
            const target = event.target.closest(`.${itemClassName}`);
            if (!dragged || !target || dragged === target) {
                return;
            }

            const rect = target.getBoundingClientRect();
            const before = event.clientY < rect.top + rect.height / 2;
            list.insertBefore(dragged, before ? target : target.nextSibling);
        });

        const syncFromInput = () => {
            ensureSourceToggleOptions();
            const availableOrder = resolveAvailableOrder();
            const availableSet = new Set(availableOrder);
            const hasAvailabilityFilter = Array.isArray(state.platforms) && state.platforms.length > 0;

            if (hasAvailabilityFilter && availableOrder.length === 0) {
                applyEmptyState(availableOrder);
                return;
            }

            let order = normalizeProviderOrder(input.value || '', allowedOrder)
                .filter((value) => !hasAvailabilityFilter || availableSet.has(value));
            if (order.length === 0 && availableOrder.length > 0) {
                order = [availableOrder[0]];
            }
            input.value = order.join(',');
            list.innerHTML = '';
            order.forEach((value) => {
                list.appendChild(createOrderItem(value));
            });
            updateValue();
        };

        if (sourceToggles) {
            sourceToggles.addEventListener('change', (event) => {
                const target = event.target;
                if (!(target instanceof HTMLInputElement) || target.type !== 'checkbox' || target.disabled) {
                    return;
                }

                const value = String(target.dataset.value || '').trim().toLowerCase();
                if (!allowedOrder.includes(value)) {
                    return;
                }

                const existing = list.querySelector(`.${itemClassName}[data-value="${value}"]`);
                if (target.checked) {
                    if (!existing) {
                        list.appendChild(createOrderItem(value));
                    }
                    updateValue();
                    return;
                }

                const currentOrder = getOrder();
                if (currentOrder.length <= 1 && currentOrder.includes(value)) {
                    target.checked = true;
                    return;
                }

                existing?.remove();
                updateValue();
            });
        }

        state[options.syncStateKey] = syncFromInput;
        syncFromInput();
    }

    function setupLyricsFallbackOrder() {
        setupProviderOrderControl({
            dropdownId: 'lyricsFallbackOrderDropdown',
            triggerId: 'lyricsFallbackOrderTrigger',
            menuId: 'lyricsFallbackOrderMenu',
            listId: 'lyricsFallbackOrderList',
            inputId: 'lyricsFallbackOrder',
            sourceToggleContainerId: 'lyricsFallbackSources',
            syncStateKey: 'syncLyricsFallbackOrder',
            allowedOrder: LYRICS_SOURCE_ORDER,
            capabilityType: 'lyrics',
            itemClassName: 'lyrics-order-item',
            noSourcesText: 'No enabled lyrics sources',
            getLabel: (value) => getLyricsSourceLabel(value),
            handleIconName: 'drag_handle',
            setHandleAriaHidden: true,
            syncDefaultSource: (availableOrder, inputValue) => {
                applyDefaultSourceAvailability('lyricsDefaultSource', LYRICS_SOURCE_ORDER, availableOrder);
                syncDefaultSourceSelectFromOrder('lyricsDefaultSource', inputValue, LYRICS_SOURCE_ORDER);
            }
        });
    }

    function setupArtworkOrderControl(options) {
        const labelMap = options.labelMap || {
            apple: 'iTunes',
            deezer: 'Deezer',
            spotify: 'Spotify'
        };

        setupProviderOrderControl({
            ...options,
            labelMap,
            allowedOrder: Array.isArray(options.allowedOrder) && options.allowedOrder.length > 0
                ? options.allowedOrder
                : Object.keys(labelMap),
            noSourcesText: options.noSourcesText || 'No enabled artwork sources',
            getLabel: options.getLabel || ((value) => labelMap[value] || getSourceLabel(value)),
            itemClassName: options.itemClassName || 'artwork-order-item',
            handleIconName: options.handleIconName || 'drag_handle',
            setHandleAriaHidden: options.setHandleAriaHidden ?? true,
            syncDefaultSource: options.defaultSelectId && Array.isArray(options.allowedOrder)
                ? (availableOrder, inputValue) => {
                    applyDefaultSourceAvailability(options.defaultSelectId, options.allowedOrder, availableOrder);
                    syncDefaultSourceSelectFromOrder(options.defaultSelectId, inputValue, options.allowedOrder);
                }
                : null
        });
    }

    function setupArtworkFallbackOrder() {
        setupArtworkOrderControl({
            dropdownId: "artworkFallbackOrderDropdown",
            triggerId: "artworkFallbackOrderTrigger",
            menuId: "artworkFallbackOrderMenu",
            listId: "artworkFallbackOrderList",
            inputId: "artworkFallbackOrder",
            syncStateKey: "syncArtworkFallbackOrder",
            defaultSelectId: "artworkDefaultSource",
            allowedOrder: ARTWORK_SOURCE_ORDER,
            sourceToggleContainerId: "artworkFallbackSources",
            capabilityType: "artwork"
        });
    }

    function setupArtistArtworkFallbackOrder() {
        setupArtworkOrderControl({
            dropdownId: "artistArtworkFallbackOrderDropdown",
            triggerId: "artistArtworkFallbackOrderTrigger",
            menuId: "artistArtworkFallbackOrderMenu",
            listId: "artistArtworkFallbackOrderList",
            inputId: "artistArtworkFallbackOrder",
            syncStateKey: "syncArtistArtworkFallbackOrder",
            defaultSelectId: "artistArtworkDefaultSource",
            allowedOrder: ARTIST_ARTWORK_SOURCE_ORDER,
            sourceToggleContainerId: "artistArtworkFallbackSources",
            capabilityType: "artistArtwork"
        });
    }

    function normalizeEmbedLyricsFormat(value) {
        const selected = [];
        String(value || "")
            .split(",")
            .map((token) => token.trim().toLowerCase())
            .filter(Boolean)
            .forEach((token) => {
                let values = [];
                if (token === "both" || token === "richlyrics" || token === "rich-lyrics" || token === "lyrics" || token === "all") {
                    values = ["lrc", "ttml"];
                } else if (token === "lrc+ttml" || token === "ttml+lrc") {
                    values = ["lrc", "ttml"];
                } else if (token === "lrc" || token === "standard-lrc" || token === "synced" || token === "synced-lyrics") {
                    values = ["lrc"];
                } else if (token === "elrc" || token === "enhanced-lrc" || token === "enhanced-synchronized-lyrics") {
                    values = ["lrc"];
                } else if (token === "ttml") {
                    values = ["ttml"];
                }
                values.forEach((format) => {
                    if (!selected.includes(format)) {
                        selected.push(format);
                    }
                });
            });
        if (selected.length === 0) {
            selected.push("lrc", "ttml");
        }
        return selected.join(",");
    }

    function normalizeLyricsTypeToken(value) {
        const normalized = String(value || "").trim().toLowerCase();
        if (!normalized) {
            return "";
        }

        if (LYRICS_TYPE_OPTIONS.some((option) => option.value === normalized)) {
            return normalized;
        }

        return LYRICS_TYPE_ALIASES[normalized] || "";
    }

    function normalizeLyricsTypeSetting(value) {
        const raw = String(value || "");
        const seen = new Set();
        const selected = [];

        raw.split(",").forEach((token) => {
            const normalized = normalizeLyricsTypeToken(token);
            if (!normalized || seen.has(normalized)) {
                return;
            }
            seen.add(normalized);
            selected.push(normalized);
        });

        if (selected.length === 0) {
            selected.push(...DEFAULT_LYRICS_TYPE_SELECTION.split(","));
        }

        return selected.join(",");
    }

    function parseLyricsTypeSetting(value) {
        return normalizeLyricsTypeSetting(value).split(",").filter(Boolean);
    }

    // Mirrors LyricsSettingsPolicy.NormalizeLyricsTypeOrder: aliases map, duplicates and
    // unknown tokens drop, the supplied rich order is preserved, missing rich types are
    // appended in the legacy default order, and plain lyrics are pinned last when supplied.
    // This is a pure preference string: it never enables a type.
    function normalizeLyricsTypeOrderSetting(value) {
        const seen = new Set();
        const rich = [];
        let plain = false;

        String(value || "")
            .split(",")
            .map((token) => normalizeLyricsTypeToken(token))
            .forEach((token) => {
                if (!token || seen.has(token)) {
                    return;
                }
                seen.add(token);
                if (token === LYRICS_TYPE_PLAIN) {
                    plain = true;
                    return;
                }
                rich.push(token);
            });

        LYRICS_TYPE_ORDER_RICH.forEach((richType) => {
            if (!seen.has(richType)) {
                rich.push(richType);
            }
        });

        if (plain) {
            rich.push(LYRICS_TYPE_PLAIN);
        }

        return rich.join(",");
    }

    function setupLyricsTypeOrderDropdown() {
        const dropdown = document.getElementById("lyricsTypeOrderDropdown");
        const trigger = document.getElementById("lyricsTypeOrderTrigger");
        const menu = document.getElementById("lyricsTypeOrderMenu");
        const list = document.getElementById("lyricsTypeOrderList");
        const input = document.getElementById("lyricsTypeOrder");
        const typeContainer = document.getElementById("lyricsTypeOptions");
        if (!dropdown || !trigger || !menu || !list || !input) {
            return;
        }

        const plainSelector = '.lyrics-type-order-item-plain[data-value="' + LYRICS_TYPE_PLAIN + '"]';
        const richRowSelector = ".lyrics-type-order-item:not(.lyrics-type-order-item-plain)";
        trigger.addEventListener("click", (event) => {
            event.stopPropagation();
            menu.classList.toggle("show");
        });
        menu.addEventListener("click", (event) => event.stopPropagation());
        document.addEventListener("click", () => menu.classList.remove("show"));

        const getLabel = (value) => {
            const option = LYRICS_TYPE_OPTIONS.find((candidate) => candidate.value === value);
            return option ? option.label : value;
        };
        const getPlainRow = () => list.querySelector(plainSelector);
        const richRows = () => Array.from(list.querySelectorAll(richRowSelector));
        const enabledTypes = () => {
            const lrcType = document.getElementById("lrcType");
            return new Set(parseLyricsTypeSetting((lrcType && lrcType.value) || ""));
        };

        const updateValue = () => {
            const enabled = enabledTypes();
            const rows = richRows();
            const order = [];
            rows.forEach((row) => {
                const value = normalizeLyricsTypeToken(row.dataset.value);
                if (value && LYRICS_TYPE_ORDER_RICH.includes(value) && !order.includes(value)) {
                    order.push(value);
                }
            });
            // A row removed from the markup must not lose its saved position.
            LYRICS_TYPE_ORDER_RICH.forEach((richType) => {
                if (!order.includes(richType)) {
                    order.push(richType);
                }
            });

            input.value = normalizeLyricsTypeOrderSetting(
                order.join(",") + (enabled.has(LYRICS_TYPE_PLAIN) ? "," + LYRICS_TYPE_PLAIN : ""));

            rows.forEach((row) => {
                const value = normalizeLyricsTypeToken(row.dataset.value);
                const disabled = !enabled.has(value);
                // Disabled types stay dimmed but remain reorderable preferences:
                // they are never looked up while disabled, yet their saved position
                // is kept and can still be arranged for the future.
                row.classList.toggle("lyrics-type-order-item-disabled", disabled);
                if (value && value !== LYRICS_TYPE_PLAIN) {
                    row.draggable = true;
                }
            });
            const plainIncluded = enabled.has(LYRICS_TYPE_PLAIN);
            trigger.textContent = order.map(getLabel).join(" → ") + (plainIncluded ? " → Unsynced lyrics" : "");
        };

        let dragged = null;

        list.addEventListener("dragstart", (event) => {
            const target = event.target && event.target.closest
                ? event.target.closest(".lyrics-type-order-item")
                : event.target;
            // Only the pinned plain row can never be moved.
            if (!target || target.classList.contains("lyrics-type-order-item-plain")) {
                return;
            }
            dragged = target;
            if (event.dataTransfer) {
                event.dataTransfer.setData("text/plain", target.dataset.value || "");
                event.dataTransfer.setDragImage(target, 10, 10);
            }
            target.classList.add("dragging");
        });

        list.addEventListener("dragend", () => {
            if (dragged) {
                dragged.classList.remove("dragging");
                dragged = null;
            }
            updateValue();
        });

        list.addEventListener("dragover", (event) => {
            event.preventDefault();
            const target = event.target && event.target.closest
                ? event.target.closest(richRowSelector)
                : event.target;
            if (!dragged || !target || dragged === target) {
                return;
            }

            const plainRow = getPlainRow();
            if (target === plainRow) {
                return;
            }
            const rect = typeof target.getBoundingClientRect === "function"
                ? target.getBoundingClientRect()
                : null;
            const before = !rect || event.clientY < rect.top + rect.height / 2;
            list.insertBefore(dragged, before ? target : (target.nextSibling || plainRow));
        });

        // Keyboard reordering: rich rows move among rich rows only; the plain row
        // stays pinned last. Disabled rows keep moving too — they are reordered
        // preferences, just never looked up while disabled.
        list.addEventListener("keydown", (event) => {
            if (!event.target || event.target === getPlainRow()) {
                return;
            }
            const row = event.target.closest ? event.target.closest(richRowSelector) : event.target;
            if (!row) {
                return;
            }
            if (event.key !== "ArrowUp" && event.key !== "ArrowDown") {
                return;
            }
            event.preventDefault();
            const rows = richRows();
            const index = rows.indexOf(row);
            const swapWith = event.key === "ArrowUp" ? rows[index - 1] : rows[index + 1];
            if (!swapWith) {
                return;
            }
            if (event.key === "ArrowUp") {
                list.insertBefore(row, swapWith);
            } else {
                list.insertBefore(row, swapWith.nextSibling || getPlainRow());
            }
            updateValue();
        });

        // Membership (the lrcType checkboxes) gates which rows are draggable and
        // whether plain lyrics are part of the saved order; the saved order itself
        // is preserved when a type is disabled.
        if (typeContainer) {
            typeContainer.addEventListener("change", () => updateValue());
        }

        const syncFromInput = () => {
            const order = normalizeLyricsTypeOrderSetting(input.value || "")
                .split(",")
                .filter((value) => LYRICS_TYPE_ORDER_RICH.includes(value));
            const rowsByValue = new Map(richRows().map((row) => [normalizeLyricsTypeToken(row.dataset.value), row]));
            const plainRow = getPlainRow();
            order.forEach((value) => {
                const row = rowsByValue.get(value);
                if (row) {
                    list.insertBefore(row, plainRow);
                }
            });
            updateValue();
        };

        state.syncLyricsTypeOrder = syncFromInput;
        syncFromInput();
    }

    function setupLyricsTypeDropdown() {
        const container = document.getElementById("lyricsTypeOptions");
        const input = document.getElementById("lrcType");
        if (!container || !input) {
            return;
        }

        const checkboxes = Array.from(container.querySelectorAll("input[type=\"checkbox\"][data-value]"))
            .filter((checkbox) => checkbox instanceof HTMLInputElement);

        const updateValue = () => {
            let selected = checkboxes
                .filter((checkbox) => checkbox.checked)
                .map((checkbox) => normalizeLyricsTypeToken(checkbox.dataset.value))
                .filter(Boolean);

            if (selected.length === 0) {
                const defaultCheckbox = checkboxes.find((checkbox) => checkbox.dataset.value === "lyrics");
                if (defaultCheckbox) {
                    defaultCheckbox.checked = true;
                }
                selected = ["lyrics"];
            }

            input.value = normalizeLyricsTypeSetting(selected.join(","));
        };

        const syncFromInput = () => {
            const selected = new Set(parseLyricsTypeSetting(input.value));
            checkboxes.forEach((checkbox) => {
                const value = normalizeLyricsTypeToken(checkbox.dataset.value);
                checkbox.checked = selected.has(value);
            });
            updateValue();
        };

        container.addEventListener("change", (event) => {
            if (event.target instanceof HTMLInputElement && event.target.type === "checkbox") {
                updateValue();
            }
        });

        state.syncLyricsTypeSelection = syncFromInput;
        syncFromInput();
    }

    function setupLyricsFormatOptions() {
        const input = document.getElementById("lrcFormat");
        const container = document.getElementById("lyricsFormatOptions");
        if (!(input instanceof HTMLInputElement) || !container) {
            return;
        }

        const checkboxes = Array.from(container.querySelectorAll("input[type=\"checkbox\"][data-value]"))
            .filter((checkbox) => checkbox instanceof HTMLInputElement);
        const allowed = new Set(LYRICS_FORMAT_OPTIONS.map((option) => option.value));

        const updateValue = () => {
            let selected = checkboxes
                .filter((checkbox) => checkbox.checked)
                .map((checkbox) => String(checkbox.dataset.value || "").trim().toLowerCase())
                .filter((value) => allowed.has(value));

            if (selected.length === 0) {
                const defaultCheckbox = checkboxes.find((checkbox) => checkbox.dataset.value === "lrc");
                if (defaultCheckbox) {
                    defaultCheckbox.checked = true;
                }
                selected = ["lrc"];
            }

            input.value = normalizeEmbedLyricsFormat(selected.join(","));
        };

        const syncFromInput = () => {
            const selected = new Set(normalizeEmbedLyricsFormat(input.value).split(",").filter(Boolean));
            checkboxes.forEach((checkbox) => {
                checkbox.checked = selected.has(String(checkbox.dataset.value || "").trim().toLowerCase());
            });
            updateValue();
        };

        checkboxes.forEach((checkbox) => {
            checkbox.addEventListener("change", updateValue);
        });

        state.syncLyricsFormatOptions = syncFromInput;
        syncFromInput();
    }

    function updateEmbedLyricsFormatVisibility() {
        const saveLyrics = document.getElementById("saveLyrics");
        const embedLyricsFormatGroup = document.getElementById("embedLyricsFormatGroup");
        const lyricsFormatOptions = document.getElementById("lyricsFormatOptions");
        const synthesizeLrcFromTtmlGroup = document.getElementById("synthesizeLrcFromTtmlGroup");
        const synthesizeTtmlFromLrcGroup = document.getElementById("synthesizeTtmlFromLrcGroup");
        const lrcFormat = document.getElementById("lrcFormat");
        const synthesizeLrcFromTtml = document.getElementById("synthesizeLrcFromTtml");
        const synthesizeTtmlFromLrc = document.getElementById("synthesizeTtmlFromLrc");
        const lrcTimingPreferenceGroup = document.getElementById("lrcTimingPreferenceGroup");
        const lrcTimingPreference = document.getElementById("lrcTimingPreference");
        if (!embedLyricsFormatGroup) {
            return;
        }

        const show = saveLyrics?.checked === true;
        const canSynthesizeLrc = show
            && document.getElementById("lyrics-format-lrc")?.checked === true
            && document.getElementById("lyrics-type-ttml")?.checked === true;
        const canSynthesizeTtml = show
            && document.getElementById("lyrics-format-ttml")?.checked === true;
        embedLyricsFormatGroup.style.display = show ? "" : "none";
        if (synthesizeLrcFromTtmlGroup) {
            synthesizeLrcFromTtmlGroup.style.display = canSynthesizeLrc ? "" : "none";
        }
        if (synthesizeTtmlFromLrcGroup) {
            synthesizeTtmlFromLrcGroup.style.display = canSynthesizeTtml ? "" : "none";
        }
        if (lrcFormat) {
            lrcFormat.disabled = !show;
        }
        if (lyricsFormatOptions) {
            lyricsFormatOptions.querySelectorAll("input[type=\"checkbox\"]").forEach((checkbox) => {
                checkbox.disabled = !show;
            });
        }
        if (synthesizeLrcFromTtml) {
            synthesizeLrcFromTtml.disabled = !canSynthesizeLrc;
        }
        if (synthesizeTtmlFromLrc) {
            synthesizeTtmlFromLrc.disabled = !canSynthesizeTtml;
        }
        const canChooseLrcTiming = show && document.getElementById("lyrics-format-lrc")?.checked === true;
        if (lrcTimingPreferenceGroup) {
            lrcTimingPreferenceGroup.style.display = canChooseLrcTiming ? "" : "none";
        }
        document.querySelectorAll("input[name=\"lrcTimingPreferenceRadio\"]").forEach((radio) => {
            radio.disabled = !canChooseLrcTiming;
        });
        if (lrcTimingPreference) {
            lrcTimingPreference.disabled = !canChooseLrcTiming;
        }
    }

    function normalizeLrcTimingPreference(value, preferEnhancedLrc) {
        const token = String(value || "").trim().toLowerCase();
        if (token === "line" || token === "line-timed" || token === "line-level" || token === "standard") {
            return "line";
        }
        if (token === "word-enhanced" || token === "word" || token === "enhanced" || token === "word-only") {
            return "word-enhanced";
        }
        if (token === "prefer-enhanced" || token === "prefer" || token === "prefer-enhanced-else-line") {
            return "prefer-enhanced";
        }
        return preferEnhancedLrc === false ? "line" : "prefer-enhanced";
    }

    function applyLrcTimingPreferenceToUI(value) {
        const normalized = normalizeLrcTimingPreference(value, true);
        const hidden = document.getElementById("lrcTimingPreference");
        if (hidden) {
            hidden.value = normalized;
        }
        document.querySelectorAll("input[name=\"lrcTimingPreferenceRadio\"]").forEach((radio) => {
            radio.checked = radio.value === normalized;
        });
    }

    function readLrcTimingPreferenceFromUI(fallback) {
        const selected = document.querySelector("input[name=\"lrcTimingPreferenceRadio\"]:checked");
        if (selected?.value) {
            return normalizeLrcTimingPreference(selected.value, true);
        }
        const hidden = document.getElementById("lrcTimingPreference");
        return normalizeLrcTimingPreference(hidden?.value || fallback, fallback !== "line");
    }

    function setTemplateInputEnabled(toggleId, groupId, inputId) {
        const toggle = document.getElementById(toggleId);
        const group = document.getElementById(groupId);
        const input = document.getElementById(inputId);
        if (!toggle || !group) {
            return;
        }

        const enabled = toggle.checked;
        group.style.opacity = enabled ? "1" : "0.55";
        if (input) {
            input.disabled = !enabled;
        }
    }

    function refreshArtworkTemplateFieldState() {
        setTemplateInputEnabled("saveArtwork", "coverImageTemplateGroup", "coverImageTemplate");
        setTemplateInputEnabled("saveArtworkArtist", "artistImageTemplateGroup", "artistImageTemplate");
        setTemplateInputEnabled("saveSquareAnimatedArtwork", "animatedArtworkSquareFileNameGroup", "animatedArtworkSquareFileName");
        setTemplateInputEnabled("saveTallAnimatedArtwork", "animatedArtworkTallFileNameGroup", "animatedArtworkTallFileName");
    }

    function setupFallbackSourceSelectors() {
        const bindings = [
            {
                selectId: "lyricsDefaultSource",
                inputId: "lyricsFallbackOrder",
                allowedOrder: LYRICS_SOURCE_ORDER,
                syncStateKey: "syncLyricsFallbackOrder"
            },
            {
                selectId: "artworkDefaultSource",
                inputId: "artworkFallbackOrder",
                allowedOrder: ARTWORK_SOURCE_ORDER,
                syncStateKey: "syncArtworkFallbackOrder"
            }
        ];

        bindings.forEach(({ selectId, inputId, allowedOrder, syncStateKey }) => {
            const select = el(selectId);
            const input = el(inputId);
            if (!(select instanceof HTMLSelectElement) || !(input instanceof HTMLInputElement)) {
                return;
            }

            ensureDefaultSourceOptions(selectId, allowedOrder);
            syncDefaultSourceSelectFromOrder(selectId, input.value, allowedOrder);

            select.addEventListener("change", () => {
                input.value = buildPreferredProviderOrder(select.value, input.value, allowedOrder).join(",");
                const syncOrder = state[syncStateKey];
                if (typeof syncOrder === "function") {
                    syncOrder();
                }
                syncFallbackSourceControls();
            });
        });
    }

    function setupDownloadTagsUi() {
        setupLyricsTypeDropdown();
        setupLyricsTypeOrderDropdown();
        setupLyricsFormatOptions();

        const saveLyrics = document.getElementById("saveLyrics");
        if (saveLyrics) {
            saveLyrics.addEventListener("change", updateEmbedLyricsFormatVisibility);
        }
        ["lyrics-format-lrc", "lyrics-format-ttml", "lyrics-type-ttml"].forEach((id) => {
            document.getElementById(id)?.addEventListener("change", updateEmbedLyricsFormatVisibility);
        });
        updateEmbedLyricsFormatVisibility();

        const saveArtwork = document.getElementById("saveArtwork");
        if (saveArtwork) {
            saveArtwork.addEventListener("change", refreshArtworkTemplateFieldState);
        }

        const saveArtworkArtist = document.getElementById("saveArtworkArtist");
        if (saveArtworkArtist) {
            saveArtworkArtist.addEventListener("change", refreshArtworkTemplateFieldState);
        }
        ["saveSquareAnimatedArtwork", "saveTallAnimatedArtwork"].forEach((animatedToggleId) => {
            const animatedToggle = document.getElementById(animatedToggleId);
            if (animatedToggle) {
                animatedToggle.addEventListener("change", refreshArtworkTemplateFieldState);
            }
        });
        refreshArtworkTemplateFieldState();

        updateCoverMaintenanceTargetResolutionPolicyUI();
    }

    function insertTemplateVariable(input, value) {
        if (!input || !value) {
            return;
        }

        const start = input.selectionStart ?? input.value.length;
        const end = input.selectionEnd ?? input.value.length;
        const before = input.value.slice(0, start);
        const after = input.value.slice(end);
        input.value = `${before}${value}${after}`;
        const cursor = start + value.length;
        input.setSelectionRange(cursor, cursor);
        input.focus();
    }

    function setupTemplateVariableHelpers() {
        const variableSets = {
            track: [
                "%title%", "%artist%", "%artists%", "%allartists%", "%mainartists%",
                "%featartists%", "%album%", "%albumartist%", "%tracknumber%",
                "%tracktotal%", "%discnumber%", "%disctotal%", "%genre%", "%year%",
                "%date%", "%bpm%", "%label%", "%isrc%", "%upc%", "%explicit%",
                "%track_id%", "%album_id%", "%artist_id%"
            ],
            album: [
                "%title%", "%artist%", "%artists%", "%allartists%", "%mainartists%",
                "%featartists%", "%album%", "%albumartist%", "%tracknumber%",
                "%tracktotal%", "%discnumber%", "%disctotal%", "%genre%", "%year%",
                "%date%", "%bpm%", "%label%", "%isrc%", "%upc%", "%explicit%",
                "%track_id%", "%album_id%", "%artist_id%"
            ],
            playlist: [
                "%title%", "%artist%", "%artists%", "%allartists%", "%mainartists%",
                "%featartists%", "%album%", "%albumartist%", "%tracknumber%",
                "%tracktotal%", "%discnumber%", "%disctotal%", "%genre%", "%year%",
                "%date%", "%bpm%", "%label%", "%isrc%", "%upc%", "%explicit%",
                "%track_id%", "%album_id%", "%artist_id%", "%playlist_id%", "%position%"
            ]
        };

        document.querySelectorAll("[data-template-variables]").forEach((container) => {
            const type = container.dataset.variables || "track";
            const list = container.querySelector(".template-variables-list");
            if (!list) {
                return;
            }
            const variables = variableSets[type] || variableSets.track;
            list.innerHTML = variables
                .map((variable) => `<span class="template-variable" data-variable="${variable}">${variable}</span>`)
                .join("");
        });

        document.querySelectorAll(".template-variable").forEach((item) => {
            item.addEventListener("click", () => {
                const value = item.dataset.variable || "";
                if (!value) {
                    return;
                }
                const container = item.closest("[data-template-variables]");
                const inputId = container?.dataset.input;
                if (!inputId) {
                    return;
                }
                const input = document.getElementById(inputId);
                insertTemplateVariable(input, value);
                showToast(`Added ${value}`, "success");
            });
        });
    }

    function applyFieldValueIfPresent(id, value) {
        const field = document.getElementById(id);
        if (!field || value === undefined || value === null) {
            return;
        }

        field.value = value;
    }

    function applyFieldCheckedWhenBoolean(id, value) {
        const field = document.getElementById(id);
        if (!field || typeof value !== "boolean") {
            return;
        }

        field.checked = value;
    }

    function applyTechnicalSettingsToUI(technical) {
        if (!technical) {
            return;
        }

        applyFieldCheckedWhenBoolean("savePlaylistAsCompilation", technical.savePlaylistAsCompilation);
        applyFieldCheckedWhenBoolean("useNullSeparator", technical.useNullSeparator);
        applyFieldCheckedWhenBoolean("saveID3v1", technical.saveID3v1);
        applyFieldValueIfPresent("multiArtistSeparator", technical.multiArtistSeparator);
        applyFieldCheckedWhenBoolean("singleAlbumArtist", technical.singleAlbumArtist);
        applyFieldCheckedWhenBoolean("coverDescriptionUTF8", technical.coverDescriptionUTF8);
        applyFieldCheckedWhenBoolean("albumVariousArtists", technical.albumVariousArtists);
        applyFieldCheckedWhenBoolean("removeDuplicateArtists", technical.removeDuplicateArtists);
        applyFieldCheckedWhenBoolean("removeAlbumVersion", technical.removeAlbumVersion);
        applyFieldCheckedWhenBoolean("removeFeaturedFromAlbumTitle", technical.removeFeaturedFromAlbumTitle);
        applyFieldValueIfPresent("dateFormat", technical.dateFormat);
        applyFieldValueIfPresent("featuredToTitle", technical.featuredToTitle);
        applyFieldValueIfPresent("titleCasing", technical.titleCasing);
        applyFieldValueIfPresent("artistCasing", technical.artistCasing);
        applyFieldCheckedWhenBoolean("saveLyrics", technical.saveLyrics === true || technical.syncedLyrics === true);
        applyFieldCheckedWhenBoolean("embedLyrics", technical.embedLyrics ?? true);
        applyFieldValueIfPresent("lrcType", normalizeLyricsTypeSetting(technical.lrcType || DEFAULT_LYRICS_TYPE_SELECTION));
        applyFieldValueIfPresent("lyricsTypeOrder", normalizeLyricsTypeOrderSetting(technical.lyricsTypeOrder || DEFAULT_LYRICS_TYPE_ORDER));
        applyFieldValueIfPresent("lrcFormat", normalizeEmbedLyricsFormat(technical.lrcFormat || "richlyrics"));
        applyFieldCheckedWhenBoolean("synthesizeLrcFromTtml", technical.synthesizeLrcFromTtml ?? false);
        applyFieldCheckedWhenBoolean("synthesizeTtmlFromLrc", technical.synthesizeTtmlFromLrc ?? true);
        applyLrcTimingPreferenceToUI(normalizeLrcTimingPreference(
            technical.lrcTimingPreference,
            technical.preferEnhancedLrc ?? true));
        applyFieldCheckedWhenBoolean("lyricsFallbackEnabled", technical.lyricsFallbackEnabled);
        applyFieldValueIfPresent("lyricsFallbackOrder", technical.lyricsFallbackOrder || LYRICS_SOURCE_ORDER.join(","));
        applyFieldCheckedWhenBoolean("artworkFallbackEnabled", technical.artworkFallbackEnabled);
        applyFieldValueIfPresent("artworkFallbackOrder", technical.artworkFallbackOrder || ARTWORK_SOURCE_ORDER.join(","));
        applyFieldCheckedWhenBoolean("artistArtworkFallbackEnabled", technical.artistArtworkFallbackEnabled);
        applyFieldValueIfPresent("artistArtworkFallbackOrder", technical.artistArtworkFallbackOrder || DEFAULT_ARTIST_ARTWORK_SOURCE_ORDER.join(","));

        if (state.syncLyricsFallbackOrder) {
            state.syncLyricsFallbackOrder();
        }
        syncDefaultSourceSelectFromOrder("lyricsDefaultSource", technical.lyricsFallbackOrder, LYRICS_SOURCE_ORDER);
        if (state.syncLyricsTypeSelection) {
            state.syncLyricsTypeSelection();
        }
        if (state.syncLyricsTypeOrder) {
            state.syncLyricsTypeOrder();
        }
        if (state.syncLyricsFormatOptions) {
            state.syncLyricsFormatOptions();
        }
        if (state.syncArtworkFallbackOrder) {
            state.syncArtworkFallbackOrder();
        }
        syncDefaultSourceSelectFromOrder("artworkDefaultSource", technical.artworkFallbackOrder, ARTWORK_SOURCE_ORDER);
        if (state.syncArtistArtworkFallbackOrder) {
            state.syncArtistArtworkFallbackOrder();
        }
        syncDefaultSourceSelectFromOrder(
            "artistArtworkDefaultSource",
            technical.artistArtworkFallbackOrder ?? technical.artworkFallbackOrder,
            ARTIST_ARTWORK_SOURCE_ORDER
        );
        updateEmbedLyricsFormatVisibility();

        syncFallbackSourceControls();
        syncMultiArtistHandlingState();
    }

    async function loadLyricsSettings() {
        try {
            const shared = globalThis.DeezSpoTagSharedSettings?.get?.();
            const data = shared
                ? await shared
                : await (await fetch("/api/settings")).json();
            state.settingsCache = data?.settings || null;
            setAnimatedArtworkFormatControls(state.settingsCache?.animatedArtworkFormats || "mp4");
            setArtworkFormatControls(state.settingsCache?.localArtworkFormat || "jpg");
            applyFieldValueIfPresent("localArtworkSize", state.settingsCache?.localArtworkSize);
            applyFieldValueIfPresent("embeddedArtworkSize", state.settingsCache?.embeddedArtworkSize);
            applyFieldCheckedWhenBoolean("embedMaxQualityCover", state.settingsCache?.embedMaxQualityCover);
            applyFieldValueIfPresent("jpegImageQuality", state.settingsCache?.jpegImageQuality);
            applyFieldValueIfPresent("animatedArtworkSquareFileName", state.settingsCache?.animatedArtworkSquareFileName);
            applyFieldValueIfPresent("animatedArtworkTallFileName", state.settingsCache?.animatedArtworkTallFileName);
            refreshDownloadTagsForSource();
            // Manual external intake path input is intentionally disabled.
            // const intakeInput = el("autotag-custom-path");
            // const currentIntakeValue = String(intakeInput?.value || "").trim();
            // const configuredIntakeValue = String(state.config.customPath || "").trim();
            // const defaultIntakePath = String(state.settingsCache?.downloadLocation || "").trim();
            // if (intakeInput && !currentIntakeValue && !configuredIntakeValue && defaultIntakePath) {
            //     intakeInput.value = defaultIntakePath;
            //     state.config.customPath = defaultIntakePath;
            // }
            state.config.customPath = null;
        } catch (error) {
            console.error("Failed to load lyrics settings.", error);
            showToast("Failed to load lyrics settings.", "error");
        }
    }

    function readArtworkSettingsFromUI(baseSettings) {
        const settings = baseSettings ? { ...baseSettings } : {};
        const getValue = (id, fallback = "") => document.getElementById(id)?.value ?? fallback;
        const getChecked = (id, fallback = false) => document.getElementById(id)?.checked ?? fallback;
        const getNumber = (id, fallback = 0) => Number.parseInt(getValue(id, ""), 10) || fallback;

        settings.saveArtwork = getChecked("saveArtwork", settings.saveArtwork ?? false);
        settings.saveSquareAnimatedArtwork = getChecked("saveSquareAnimatedArtwork", settings.saveSquareAnimatedArtwork ?? false);
        settings.saveTallAnimatedArtwork = getChecked("saveTallAnimatedArtwork", settings.saveTallAnimatedArtwork ?? false);
        settings.saveAnimatedArtwork = settings.saveSquareAnimatedArtwork || settings.saveTallAnimatedArtwork;
        settings.animatedArtworkFormats = collectAnimatedArtworkFormats(settings.animatedArtworkFormats);
        settings.dlAlbumcoverForPlaylist = getChecked("dlAlbumcoverForPlaylist", settings.dlAlbumcoverForPlaylist ?? true);
        settings.saveArtworkArtist = getChecked("saveArtworkArtist", settings.saveArtworkArtist ?? false);
        settings.coverImageTemplate = getValue("coverImageTemplate", settings.coverImageTemplate ?? "cover");
        settings.animatedArtworkSquareFileName = getValue(
            "animatedArtworkSquareFileName",
            settings.animatedArtworkSquareFileName ?? "cover");
        settings.animatedArtworkTallFileName = getValue(
            "animatedArtworkTallFileName",
            settings.animatedArtworkTallFileName ?? "cover_tall");
        settings.artistImageTemplate = getValue("artistImageTemplate", settings.artistImageTemplate ?? "folder");
        settings.localArtworkFormat = collectArtworkFormats(settings.localArtworkFormat ?? "jpg");
        settings.localArtworkSize = getNumber("localArtworkSize", settings.localArtworkSize ?? 1200);
        settings.embeddedArtworkSize = getNumber("embeddedArtworkSize", settings.embeddedArtworkSize ?? 800);
        settings.embedMaxQualityCover = getChecked("embedMaxQualityCover", settings.embedMaxQualityCover ?? true);
        settings.artworkFallbackEnabled = getChecked("artworkFallbackEnabled", settings.artworkFallbackEnabled ?? true);
        settings.artworkFallbackOrder = resolveSavedFallbackOrder({
            fallbackEnabled: settings.artworkFallbackEnabled,
            defaultSourceId: "artworkDefaultSource",
            fallbackOrderValue: getValue("artworkFallbackOrder", settings.artworkFallbackOrder ?? ARTWORK_SOURCE_ORDER.join(",")),
            allowedOrder: ARTWORK_SOURCE_ORDER
        });
        settings.artistArtworkFallbackEnabled = getChecked(
            "artistArtworkFallbackEnabled",
            settings.artistArtworkFallbackEnabled ?? settings.artworkFallbackEnabled ?? true
        );
        settings.artistArtworkFallbackOrder = resolveSavedFallbackOrder({
            fallbackEnabled: settings.artistArtworkFallbackEnabled,
            defaultSourceId: "artistArtworkDefaultSource",
            fallbackOrderValue: getValue(
                "artistArtworkFallbackOrder",
                settings.artistArtworkFallbackOrder ?? settings.artworkFallbackOrder ?? DEFAULT_ARTIST_ARTWORK_SOURCE_ORDER.join(",")
            ),
            allowedOrder: ARTIST_ARTWORK_SOURCE_ORDER
        });
        const tags = settings.tags ? { ...settings.tags } : {};
        tags.coverDescriptionUTF8 = getChecked("coverDescriptionUTF8", tags.coverDescriptionUTF8 ?? false);
        settings.tags = tags;
        settings.jpegImageQuality = getNumber("jpegImageQuality", settings.jpegImageQuality ?? 90);
        settings.animatedArtworkMaxSizeMb = getNumber(
            "animatedArtworkMaxSizeMb",
            settings.animatedArtworkMaxSizeMb ?? 10
        );

        return settings;
    }

    function readTechnicalSettingsFromUI(baseTechnical) {
        const technical = baseTechnical ? { ...baseTechnical } : {};
        const getValue = (id, fallback = "") => document.getElementById(id)?.value ?? fallback;
        const getChecked = (id, fallback = false) => document.getElementById(id)?.checked ?? fallback;

        technical.savePlaylistAsCompilation = getChecked("savePlaylistAsCompilation", technical.savePlaylistAsCompilation ?? false);
        technical.useNullSeparator = getChecked("useNullSeparator", technical.useNullSeparator ?? false);
        technical.saveID3v1 = getChecked("saveID3v1", technical.saveID3v1 ?? false);
        technical.multiArtistSeparator = getValue("multiArtistSeparator", technical.multiArtistSeparator ?? "default");
        technical.singleAlbumArtist = getChecked("singleAlbumArtist", technical.singleAlbumArtist ?? true);
        technical.coverDescriptionUTF8 = getChecked("coverDescriptionUTF8", technical.coverDescriptionUTF8 ?? true);
        technical.albumVariousArtists = getChecked("albumVariousArtists", technical.albumVariousArtists ?? false);
        technical.removeDuplicateArtists = getChecked("removeDuplicateArtists", technical.removeDuplicateArtists ?? false);
        technical.removeAlbumVersion = getChecked("removeAlbumVersion", technical.removeAlbumVersion ?? false);
        technical.removeFeaturedFromAlbumTitle = getChecked("removeFeaturedFromAlbumTitle", technical.removeFeaturedFromAlbumTitle ?? false);
        technical.dateFormat = getValue("dateFormat", technical.dateFormat ?? "Y-M-D");
        technical.featuredToTitle = getValue("featuredToTitle", technical.featuredToTitle ?? "0");
        technical.titleCasing = getValue("titleCasing", technical.titleCasing ?? "nothing");
        technical.artistCasing = getValue("artistCasing", technical.artistCasing ?? "nothing");
        const lyricsEnabled = getChecked("saveLyrics", technical.saveLyrics === true || technical.syncedLyrics === true);
        technical.lrcType = normalizeLyricsTypeSetting(getValue("lrcType", technical.lrcType ?? DEFAULT_LYRICS_TYPE_SELECTION));
        technical.lyricsTypeOrder = normalizeLyricsTypeOrderSetting(
            getValue("lyricsTypeOrder", technical.lyricsTypeOrder ?? DEFAULT_LYRICS_TYPE_ORDER));
        const selectedLyricsTypes = new Set(parseLyricsTypeSetting(technical.lrcType));
        technical.syncedLyrics = lyricsEnabled && (
            selectedLyricsTypes.has("lyrics")
            || selectedLyricsTypes.has("syllable-lyrics")
            || selectedLyricsTypes.has("ttml-lyrics")
        );
        technical.saveLyrics = lyricsEnabled && selectedLyricsTypes.has("unsynced-lyrics");
        technical.embedLyrics = getChecked("embedLyrics", technical.embedLyrics ?? true);
        technical.lrcFormat = normalizeEmbedLyricsFormat(getValue("lrcFormat", technical.lrcFormat ?? "richlyrics"));
        technical.synthesizeLrcFromTtml = getChecked("synthesizeLrcFromTtml", technical.synthesizeLrcFromTtml ?? false);
        technical.synthesizeTtmlFromLrc = getChecked("synthesizeTtmlFromLrc", technical.synthesizeTtmlFromLrc ?? true);
        technical.lrcTimingPreference = readLrcTimingPreferenceFromUI(technical.lrcTimingPreference || "prefer-enhanced");
        technical.preferEnhancedLrc = technical.lrcTimingPreference !== "line";
        technical.lyricsFallbackEnabled = getChecked("lyricsFallbackEnabled", technical.lyricsFallbackEnabled ?? true);
        technical.lyricsFallbackOrder = resolveSavedFallbackOrder({
            fallbackEnabled: technical.lyricsFallbackEnabled,
            defaultSourceId: "lyricsDefaultSource",
            fallbackOrderValue: getValue("lyricsFallbackOrder", technical.lyricsFallbackOrder ?? LYRICS_SOURCE_ORDER.join(",")),
            allowedOrder: LYRICS_SOURCE_ORDER
        });
        technical.artworkFallbackEnabled = getChecked("artworkFallbackEnabled", technical.artworkFallbackEnabled ?? true);
        technical.artworkFallbackOrder = resolveSavedFallbackOrder({
            fallbackEnabled: technical.artworkFallbackEnabled,
            defaultSourceId: "artworkDefaultSource",
            fallbackOrderValue: getValue("artworkFallbackOrder", technical.artworkFallbackOrder ?? ARTWORK_SOURCE_ORDER.join(",")),
            allowedOrder: ARTWORK_SOURCE_ORDER
        });
        technical.artistArtworkFallbackEnabled = getChecked(
            "artistArtworkFallbackEnabled",
            technical.artistArtworkFallbackEnabled ?? technical.artworkFallbackEnabled ?? true
        );
        technical.artistArtworkFallbackOrder = resolveSavedFallbackOrder({
            fallbackEnabled: technical.artistArtworkFallbackEnabled,
            defaultSourceId: "artistArtworkDefaultSource",
            fallbackOrderValue: getValue(
                "artistArtworkFallbackOrder",
                technical.artistArtworkFallbackOrder ?? technical.artworkFallbackOrder ?? DEFAULT_ARTIST_ARTWORK_SOURCE_ORDER.join(",")
            ),
            allowedOrder: ARTIST_ARTWORK_SOURCE_ORDER
        });

        return technical;
    }

    function readProfileScopedExtrasFromUI(baseData) {
        const base = baseData && typeof baseData === "object" ? baseData : {};
        const readFormFieldValue = (field, fallback = "") => {
            if (field instanceof HTMLInputElement || field instanceof HTMLTextAreaElement || field instanceof HTMLSelectElement) {
                return String(field.value).trim();
            }
            return String(fallback ?? "").trim();
        };
        const getInputValue = (id, fallback = "") => {
            const field = el(id);
            return readFormFieldValue(field, fallback);
        };
        const getInputChecked = (id, fallback = false) => {
            const field = el(id);
            return field instanceof HTMLInputElement
                ? field.checked
                : fallback === true;
        };
        const getInputNumber = (id, fallback = 0, min = 0, max = Number.MAX_SAFE_INTEGER) => {
            const field = el(id);
            if (!(field instanceof HTMLInputElement || field instanceof HTMLTextAreaElement || field instanceof HTMLSelectElement)) {
                return fallback;
            }
            const parsed = Number.parseInt(String(field.value).trim(), 10);
            if (!Number.isFinite(parsed)) {
                return fallback;
            }
            return Math.min(max, Math.max(min, parsed));
        };
        const getBaseBool = (key, fallback = false) => typeof base[key] === "boolean" ? base[key] : fallback;
        const getBaseString = (key, fallback = "") => {
            const raw = base[key];
            return typeof raw === "string" && raw.trim().length > 0 ? raw.trim() : fallback;
        };
        const getBaseNumber = (key, fallback = 0, min = 0, max = Number.MAX_SAFE_INTEGER) => {
            const parsed = Number.parseInt(String(base[key] ?? ""), 10);
            if (!Number.isFinite(parsed)) {
                return fallback;
            }
            return Math.min(max, Math.max(min, parsed));
        };

        const profileScoped = {
            tracknameTemplate: getInputValue("autotag-trackname-template", getBaseString("tracknameTemplate", "")),
            renameSpotifyArtistFolders: getInputChecked(
                "enhancementRenameSpotifyArtistFolders",
                getBaseBool("renameSpotifyArtistFolders", DEFAULT_RENAME_SPOTIFY_ARTIST_FOLDERS)
            ),
            saveArtwork: getInputChecked("saveArtwork", getBaseBool("saveArtwork", false)),
            animatedArtworkFormats: collectAnimatedArtworkFormats(getBaseString("animatedArtworkFormats", "mp4")),
            dlAlbumcoverForPlaylist: getInputChecked("dlAlbumcoverForPlaylist", getBaseBool("dlAlbumcoverForPlaylist", true)),
            saveArtworkArtist: getInputChecked("saveArtworkArtist", getBaseBool("saveArtworkArtist", false)),
            coverImageTemplate: getInputValue("coverImageTemplate", getBaseString("coverImageTemplate", "cover")),
            animatedArtworkSquareFileName: getInputValue(
                "animatedArtworkSquareFileName",
                getBaseString("animatedArtworkSquareFileName", "cover")),
            animatedArtworkTallFileName: getInputValue(
                "animatedArtworkTallFileName",
                getBaseString("animatedArtworkTallFileName", "cover_tall")),
            artistImageTemplate: getInputValue("artistImageTemplate", getBaseString("artistImageTemplate", "folder")),
            localArtworkFormat: collectArtworkFormats(getBaseString("localArtworkFormat", "jpg")),
            localArtworkSize: getInputNumber("localArtworkSize", getBaseNumber("localArtworkSize", 1200, 100, 5000), 100, 5000),
            embeddedArtworkSize: getInputNumber("embeddedArtworkSize", getBaseNumber("embeddedArtworkSize", 800, 100, 5000), 100, 5000),
            embedMaxQualityCover: getInputChecked("embedMaxQualityCover", getBaseBool("embedMaxQualityCover", true)),
            jpegImageQuality: getInputNumber(
                "jpegImageQuality",
                getBaseNumber("jpegImageQuality", 90, 1, 100),
                1,
                100
            ),
            animatedArtworkMaxSizeMb: getInputNumber(
                "animatedArtworkMaxSizeMb",
                getBaseNumber("animatedArtworkMaxSizeMb", 10, 1, 200),
                1,
                200
            ),
            recentDownloadWindowDays: normalizeRecentDownloadWindowDays(getInputNumber(
                "enhancementRecentDownloadWindowDays",
                getBaseNumber("recentDownloadWindowDays", DEFAULT_RECENT_DOWNLOAD_WINDOW_DAYS, 0, 3650),
                0,
                3650
            )),
            recentDownloadEnhancementTime: normalizeRecentDownloadEnhancementTime(getInputValue(
                "enhancementRecentDownloadTime",
                getBaseString("recentDownloadEnhancementTime", DEFAULT_RECENT_DOWNLOAD_ENHANCEMENT_TIME)
            ))
        };

        return profileScoped;
    }

    function applyProfileScopedExtrasToUI(data) {
        const source = data && typeof data === "object" ? data : null;
        if (!source) {
            return;
        }

        applyFieldValueIfPresent("autotag-trackname-template", source.tracknameTemplate);
        applyFieldCheckedWhenBoolean("enhancementRenameSpotifyArtistFolders", source.renameSpotifyArtistFolders);

        applyFieldCheckedWhenBoolean("saveArtwork", source.saveArtwork);
        applyFieldCheckedWhenBoolean("saveSquareAnimatedArtwork", source.saveSquareAnimatedArtwork);
        applyFieldCheckedWhenBoolean("saveTallAnimatedArtwork", source.saveTallAnimatedArtwork);
        setAnimatedArtworkFormatControls(source.animatedArtworkFormats || "mp4");
        applyFieldCheckedWhenBoolean("dlAlbumcoverForPlaylist", source.dlAlbumcoverForPlaylist);
        applyFieldCheckedWhenBoolean("saveArtworkArtist", source.saveArtworkArtist);
        applyFieldValueIfPresent("coverImageTemplate", source.coverImageTemplate);
        applyFieldValueIfPresent("animatedArtworkSquareFileName", source.animatedArtworkSquareFileName);
        applyFieldValueIfPresent("animatedArtworkTallFileName", source.animatedArtworkTallFileName);
        applyFieldValueIfPresent("artistImageTemplate", source.artistImageTemplate);
        setArtworkFormatControls(source.localArtworkFormat || "jpg");
        applyFieldValueIfPresent("localArtworkSize", source.localArtworkSize);
        applyFieldValueIfPresent("embeddedArtworkSize", source.embeddedArtworkSize);
        applyFieldCheckedWhenBoolean("embedMaxQualityCover", source.embedMaxQualityCover);

        if (source.jpegImageQuality !== undefined && source.jpegImageQuality !== null) {
            const parsedQuality = Number.parseInt(String(source.jpegImageQuality), 10);
            if (Number.isFinite(parsedQuality)) {
                applyFieldValueIfPresent("jpegImageQuality", Math.min(100, Math.max(1, parsedQuality)));
            }
        }

        if (source.animatedArtworkMaxSizeMb !== undefined && source.animatedArtworkMaxSizeMb !== null) {
            const parsedMaxSize = Number.parseInt(String(source.animatedArtworkMaxSizeMb), 10);
            if (Number.isFinite(parsedMaxSize)) {
                applyFieldValueIfPresent("animatedArtworkMaxSizeMb", Math.min(200, Math.max(1, parsedMaxSize)));
            }
        }

        const fallbackRecentWindowDays = source.libraryFolderSettings
            ? convertRecentWindowHoursToDays(Number.parseInt(String(source.libraryFolderSettings.recentDownloadWindowHours ?? ""), 10))
            : null;
        const recentWindowDays = source.recentDownloadWindowDays ?? fallbackRecentWindowDays;
        if (recentWindowDays !== undefined && recentWindowDays !== null) {
            const parsedDays = Number.parseInt(String(recentWindowDays), 10);
            if (Number.isFinite(parsedDays)) {
                applyFieldValueIfPresent(
                    "enhancementRecentDownloadWindowDays",
                    normalizeRecentDownloadWindowDays(parsedDays)
                );
                const daysField = el("enhancementRecentDownloadWindowDays");
                if (daysField instanceof HTMLInputElement) {
                    daysField.dataset.previousDays = daysField.value;
                }
            }
        }
        applyFieldValueIfPresent(
            "enhancementRecentDownloadTime",
            normalizeRecentDownloadEnhancementTime(source.recentDownloadEnhancementTime));

        refreshArtworkTemplateFieldState();
        renderFolderStructurePreview();
    }

    function loadItunesArtOptions() {
        const animatedControls = getAnimatedArtworkControls();
        if (animatedControls.length === 0) {
            return;
        }
        ensureCustomDefaults();
        const configured = state.config?.custom?.itunes?.animated_artwork;
        const animatedValue = typeof configured === "boolean"
            ? configured
            : false;
        setAnimatedArtworkControls(animatedValue);
    }

    function getAnimatedArtworkControls() {
        return [
            "saveSquareAnimatedArtwork",
            "saveTallAnimatedArtwork"
        ]
            .map((id) => el(id))
            .filter((field) => field instanceof HTMLInputElement);
    }

    function setAnimatedArtworkControls(value) {
        getAnimatedArtworkControls().forEach((field) => {
            field.checked = value === true;
        });
    }

    function getAnimatedArtworkValue(fallback = false) {
        const controls = getAnimatedArtworkControls();
        if (controls.length === 0) {
            return fallback === true;
        }
        return controls.some((field) => field.checked);
    }

    function normalizeAnimatedArtworkFormats(value) {
        const raw = Array.isArray(value)
            ? value
            : String(value || "mp4").split(",");
        const allowed = ["mp4", "webp", "gif"];
        const selected = raw
            .map((entry) => String(entry || "").trim().replace(/^\./, "").toLowerCase())
            .filter((entry, index, list) => allowed.includes(entry) && list.indexOf(entry) === index);
        return selected.length ? selected : ["mp4"];
    }

    function setAnimatedArtworkFormatControls(value) {
        const formats = new Set(normalizeAnimatedArtworkFormats(value));
        [
            ["animatedArtworkFormatMp4", "mp4"],
            ["animatedArtworkFormatWebp", "webp"],
            ["animatedArtworkFormatGif", "gif"]
        ].forEach(([id, format]) => {
            const field = el(id);
            if (field instanceof HTMLInputElement) {
                field.checked = formats.has(format);
            }
        });
    }

    function collectAnimatedArtworkFormats(fallback = "mp4") {
        const pairs = [
            ["animatedArtworkFormatMp4", "mp4"],
            ["animatedArtworkFormatWebp", "webp"],
            ["animatedArtworkFormatGif", "gif"]
        ];
        const selected = pairs
            .filter(([id]) => {
                const field = el(id);
                return field instanceof HTMLInputElement && field.checked;
            })
            .map(([, format]) => format);
        return (selected.length ? selected : normalizeAnimatedArtworkFormats(fallback)).join(",");
    }

    function normalizeArtworkFormats(value) {
        const text = String(value || "jpg").trim().toLowerCase();
        const raw = text === "both" ? ["jpg", "png"] : text.split(",");
        const selected = new Set(raw.map((entry) => entry.trim().replace(/^\./, "").replace(/^jpeg$/, "jpg")));
        const normalized = ["jpg", "png", "webp"].filter((format) => selected.has(format));
        return normalized.length ? normalized : ["jpg"];
    }

    function setArtworkFormatControls(value) {
        const formats = new Set(normalizeArtworkFormats(value));
        [["artworkFormatJpeg", "jpg"], ["artworkFormatPng", "png"], ["artworkFormatWebp", "webp"]]
            .forEach(([id, format]) => {
                const field = el(id);
                if (field instanceof HTMLInputElement) field.checked = formats.has(format);
            });
        const all = el("artworkFormatAll");
        if (all instanceof HTMLInputElement) all.checked = formats.size === 3;
        const hidden = el("localArtworkFormat");
        if (hidden instanceof HTMLInputElement) hidden.value = [...formats].join(",");
        const trigger = el("artworkFormatTrigger");
        if (trigger instanceof HTMLButtonElement) {
            const labels = { jpg: "JPEG", png: "PNG", webp: "WebP" };
            trigger.textContent = ["jpg", "png", "webp"]
                .filter((format) => formats.has(format))
                .map((format) => labels[format])
                .join(", ");
        }
    }

    function collectArtworkFormats(fallback = "jpg") {
        const selected = [["artworkFormatJpeg", "jpg"], ["artworkFormatPng", "png"], ["artworkFormatWebp", "webp"]]
            .filter(([id]) => el(id)?.checked)
            .map(([, format]) => format);
        const normalized = selected.length ? selected : normalizeArtworkFormats(fallback);
        setArtworkFormatControls(normalized.join(","));
        return normalized.join(",");
    }

    function setupArtworkFormatDropdown() {
        const trigger = el("artworkFormatTrigger");
        const menu = el("artworkFormatMenu");
        if (!(trigger instanceof HTMLButtonElement) || !(menu instanceof HTMLElement)) return;
        trigger.addEventListener("click", (event) => {
            event.stopPropagation();
            menu.classList.toggle("show");
        });
        menu.addEventListener("click", (event) => event.stopPropagation());
        document.addEventListener("click", () => menu.classList.remove("show"));
    }

    async function startAutoTag() {
        const destinationId = Number.parseInt(String(el("autotag-move-success-library")?.value || ""), 10);
        const destination = getSuccessLibraryById(destinationId);
        if (!destination) {
            const message = "Select a library destination before running manual enrichment.";
            setExternalStartStatus(message);
            showToast(message, "warning");
            return;
        }

        if (destination.autoTagProfileId
            && String(state.activeProfileId || "").toLowerCase() !== destination.autoTagProfileId.toLowerCase()) {
            loadProfile({ profileId: destination.autoTagProfileId, silent: true });
        }
        if (destination.autoTagProfileId
            && String(state.activeProfileId || "").toLowerCase() === destination.autoTagProfileId.toLowerCase()) {
            try {
                await upsertProfileFromUi({ silent: true, requireActiveProfile: true, reconcileUi: false });
            } catch (error) {
                const message = `Failed to save the destination profile before manual enrichment: ${error?.message || error}`;
                setExternalStartStatus(message);
                showToast(message, "error");
                return;
            }
        }

        const releasePreference = document.querySelector('input[name="manualReleasePreference"]:checked')?.value === "single"
            ? "single"
            : "album";
        const forceFingerprint = true;
        setExternalStartStatus("Claiming staged files for manual enrichment...");

        const response = await fetch("/api/autotag/enhancement/start", {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({
                scope: "full",
                features: ["manual-enrichment"],
                folderIds: [destination.id],
                releasePreference,
                forceFingerprint
            })
        });

        if (!response.ok) {
            const message = await response.text();
            setExternalStartStatus(message || "Failed to start manual enrichment.");
            showToast(message || "Failed to start manual enrichment.", "error");
            return;
        }

        const data = await response.json();
        state.jobId = data.jobId;
        localStorage.setItem("autotagJobId", data.jobId);
        updateStatus("Running", data.status || "running");
        if (hasStatusUI()) {
            schedulePoll();
        }
        setExternalStartStatus("Manual enrichment started.");
        showToast("Manual enrichment started.", "success");
    }

    async function fetchJobById(jobId) {
        const id = String(jobId || "").trim();
        if (!id) {
            return null;
        }

        try {
            const response = await fetch(`/api/autotag/jobs/${encodeURIComponent(id)}`);
            if (!response.ok) {
                return null;
            }
            return await response.json();
        } catch (error) {
            console.debug("Failed to fetch AutoTag job by id.", error);
            return null;
        }
    }

    async function fetchLatestJob() {
        try {
            const response = await fetch("/api/autotag/jobs/latest");
            if (!response.ok) {
                return null;
            }
            return await response.json();
        } catch (error) {
            console.debug("Failed to fetch latest AutoTag job.", error);
            return null;
        }
    }

    function isAutoTagJobActive(job) {
        const status = String(job?.status || "").trim().toLowerCase();
        return status === "running" || status === "queued";
    }

    function rememberActiveAutoTagJob(jobId) {
        const id = String(jobId || "").trim();
        if (!id) {
            return;
        }

        state.jobId = id;
        localStorage.setItem("autotagJobId", id);
    }

    async function resolveActiveAutoTagJobId() {
        const inMemoryId = String(state.jobId || "").trim();
        if (inMemoryId) {
            const currentJob = await fetchJobById(inMemoryId);
            if (isAutoTagJobActive(currentJob)) {
                rememberActiveAutoTagJob(currentJob.id || inMemoryId);
                return state.jobId;
            }
        }

        const storedId = String(localStorage.getItem("autotagJobId") || "").trim();
        if (storedId) {
            const storedJob = await fetchJobById(storedId);
            if (isAutoTagJobActive(storedJob)) {
                rememberActiveAutoTagJob(storedJob.id || storedId);
                return state.jobId;
            }
        }

        const latestJob = await fetchLatestJob();
        if (isAutoTagJobActive(latestJob)) {
            rememberActiveAutoTagJob(latestJob.id);
            return state.jobId;
        }

        state.jobId = null;
        localStorage.removeItem("autotagJobId");
        return null;
    }

    async function stopAutoTag() {
        const activeJobId = await resolveActiveAutoTagJobId();
        if (!activeJobId) {
            showToast("No active AutoTag job.", "warning");
            return;
        }

        const response = await fetch(`/api/autotag/jobs/${encodeURIComponent(activeJobId)}/stop`, {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({ actor: "user" })
        });
        if (!response.ok) {
            if (response.status === 404) {
                localStorage.removeItem("autotagJobId");
                showToast("AutoTag job is no longer running.", "warning");
                return;
            }
            showToast("Failed to stop AutoTag.", "error");
            return;
        }

        const payload = await response.json().catch(() => null);
        const stopStatus = String(payload?.status || "paused");
        updateStatus(activeJobId, stopStatus);
        localStorage.removeItem("autotagJobId");
        if (stopStatus === "canceled") {
            showToast("AutoTag run canceled.", "success");
        } else if (stopStatus === "interrupted") {
            showToast("AutoTag run interrupted — resume from the banner when it reappears.", "success");
        } else {
            showToast("AutoTag paused — resume from the banner when it reappears.", "success");
        }
    }

    function hasStatusUI() {
        return el("autotag-job") && el("autotag-state") && el("autotag-updated") && el("autotag-log");
    }

    function updateStatus(job, stateText) {
        if (!hasStatusUI()) {
            return;
        }
        el("autotag-job").textContent = job;
        el("autotag-state").textContent = stateText;
        el("autotag-updated").textContent = new Date().toLocaleTimeString();
    }

    async function pollJob() {
        if (!hasStatusUI()) {
            return;
        }

        try {
            const activeJobId = await resolveActiveAutoTagJobId();
            if (!activeJobId) {
                return;
            }

            const response = await fetch(`/api/autotag/jobs/${encodeURIComponent(activeJobId)}`);
            if (!response.ok) {
                updateStatus(activeJobId, "unavailable");
                return;
            }

            const job = await response.json();
            rememberActiveAutoTagJob(job.id || activeJobId);
            updateStatus(job.id, job.status);
            el("autotag-log").textContent = (job.logs || []).join("\n");

            if (job.status === "running") {
                schedulePoll();
            } else {
                // Do not silently forget the run: surface the resume banner for
                // paused/interrupted enhancement jobs before clearing the stored id.
                if (window.EnhancementResume?.offerResume) {
                    window.EnhancementResume.offerResume(job.id || activeJobId, job);
                }
                localStorage.removeItem("autotagJobId");
            }
        } catch (error) {
            console.debug("AutoTag status polling failed.", error);
            updateStatus(state.jobId || "unknown", "error");
        }
    }

    function schedulePoll() {
        if (state.pollTimer) {
            clearTimeout(state.pollTimer);
        }
        state.pollTimer = setTimeout(pollJob, 2000);
    }

    function resetForm() {
        state.config = structuredClone(DEFAULT_CONFIG);
        loadConfigToUI();
        showToast("AutoTag settings reset.", "info");
    }

    async function loadProfiles() {
        state.profilesLoaded = false;
        try {
            const response = await fetch("/api/tagging/profiles");
            if (!response.ok) {
                throw new Error("Failed to load profiles");
            }
            state.profiles = await response.json();
        } catch (error) {
            console.warn("Failed to load AutoTag profiles", error);
            state.profiles = [];
        } finally {
            state.profilesLoaded = true;
        }
        renderProfileSelect();
        restoreActiveProfileSelection();
    }

    async function initAutoTagDefaultsPanel() {
        try {
            await loadAutoTagDefaults();
        } catch (error) {
            console.error("Failed to load AutoTag defaults.", error);
            showToast("Failed to load enhancement defaults.", "error");
        }

        const activeProfile = getActiveProfile() || getSelectedProfile();
        const activeAutoTagData = activeProfile?.autoTag
            || activeProfile?.AutoTag
            || null;
        if (activeAutoTagData && typeof activeAutoTagData === "object") {
            applyProfileScopedExtrasToUI(activeAutoTagData);
        }
    }

    function renderProfileSelect() {
        const select = el("autotag-profile-select");
        if (!select) {
            return;
        }
        select.innerHTML = "";
        const placeholder = document.createElement("option");
        placeholder.value = "";
        placeholder.textContent = "Select a profile";
        select.appendChild(placeholder);
        state.profiles.forEach((profile) => {
            const opt = document.createElement("option");
            opt.value = profile.id;
            opt.textContent = profile.name;
            select.appendChild(opt);
        });
        if (state.activeProfileId) {
            select.value = state.activeProfileId;
        }
    }

    async function readApiErrorMessage(response) {
        const payload = await response.clone().json().catch(() => null);
        const payloadMessage = payload?.message || payload?.error || payload?.title;
        if (typeof payloadMessage === "string" && payloadMessage.trim()) {
            return payloadMessage.trim();
        }

        const rawText = await response.text().catch(() => "");
        if (typeof rawText === "string" && rawText.trim()) {
            return rawText.trim();
        }

        return `HTTP ${response.status}`;
    }

    function normalizeAutoTagDefaults(defaults) {
        const source = defaults && typeof defaults === "object" ? defaults : {};
        const parsedRecentWindow = Number.parseInt(String(source.recentDownloadWindowHours ?? ""), 10);
        const recentDownloadWindowHours = Number.isFinite(parsedRecentWindow) && parsedRecentWindow >= 0
            ? parsedRecentWindow
            : DEFAULT_RECENT_DOWNLOAD_WINDOW_HOURS;
        return {
            defaultFileProfile: typeof source.defaultFileProfile === "string" && source.defaultFileProfile.trim()
                ? source.defaultFileProfile.trim()
                : null,
            librarySchedules: source.librarySchedules && typeof source.librarySchedules === "object"
                ? { ...source.librarySchedules }
                : {},
            recentDownloadWindowHours,
            renameSpotifyArtistFolders: source.renameSpotifyArtistFolders !== false
        };
    }

    function normalizeRecentDownloadWindowDays(value) {
        const parsed = Number.parseInt(String(value ?? ""), 10);
        if (!Number.isFinite(parsed) || parsed <= 0) {
            return 0;
        }

        return Math.min(3650, Math.max(MIN_RECENT_DOWNLOAD_WINDOW_DAYS, parsed));
    }

    function normalizeRecentDownloadEnhancementTime(value) {
        const raw = String(value || "").trim();
        const match = raw.match(/^([01]?\d|2[0-3]):([0-5]\d)/);
        if (!match) {
            return DEFAULT_RECENT_DOWNLOAD_ENHANCEMENT_TIME;
        }

        return `${String(match[1]).padStart(2, "0")}:${match[2]}`;
    }

    function convertRecentWindowHoursToDays(hours) {
        const normalizedHours = Number.isFinite(hours) && hours >= 0
            ? hours
            : DEFAULT_RECENT_DOWNLOAD_WINDOW_HOURS;
        if (normalizedHours === 0) {
            return 0;
        }
        return Math.max(1, Math.round(normalizedHours / 24));
    }

    async function loadAutoTagDefaults() {
        state.autoTagDefaultsLoaded = false;
        try {
            const response = await fetch("/api/autotag/defaults");
            if (!response.ok) {
                throw new Error(await readApiErrorMessage(response));
            }
            const defaults = await response.json().catch(() => null);
            state.autoTagDefaults = normalizeAutoTagDefaults(defaults);
        } finally {
            state.autoTagDefaultsLoaded = true;
        }
    }

    function getProfileAutoTagSnapshot(profile) {
        const rawAutoTag = profile?.autoTag || {};
        const currentConfig = readConfigFromUI();
        const profileScopedExtras = readProfileScopedExtrasFromUI(rawAutoTag);
        if (!rawAutoTag || typeof rawAutoTag !== "object") {
            return {
                ...currentConfig,
                ...profileScopedExtras
            };
        }

        const snapshot = structuredClone(rawAutoTag);
        const mergedSnapshot = {
            ...snapshot,
            ...currentConfig,
            ...profileScopedExtras
        };
        // Canonical form uses saveArtwork only.
        delete mergedSnapshot.albumArtFile;
        return mergedSnapshot;
    }

    function buildProfileUpsertPayload({ existing = null, profileId = null, name, isDefault = false, applyToRuntime = false }) {
        return {
            id: profileId,
            name,
            isDefault,
            tagConfig: null,
            autoTag: getProfileAutoTagSnapshot(existing),
            folderStructure: readFolderStructureFromUI(),
            technical: readTechnicalSettingsFromUI(existing?.technical || null),
            verification: structuredClone(existing?.verification || null),
            applyToRuntime: applyToRuntime === true
        };
    }

    function resolveProfileSaveTarget(name, selectedProfile, activeProfile) {
        const normalizedName = typeof name === "string" ? name.trim() : "";
        const selectedName = String(selectedProfile?.name || "").trim();
        const activeName = String(activeProfile?.name || "").trim();
        const selectedMatchesName = selectedProfile && selectedName.localeCompare(normalizedName, undefined, { sensitivity: "accent" }) === 0;
        const activeMatchesName = activeProfile && activeName.localeCompare(normalizedName, undefined, { sensitivity: "accent" }) === 0;

        if (selectedMatchesName) {
            return {
                existing: selectedProfile,
                profileId: selectedProfile.id || state.activeProfileId || null,
                isDefault: Boolean(selectedProfile?.isDefault)
            };
        }

        if (activeMatchesName) {
            return {
                existing: activeProfile,
                profileId: activeProfile.id || state.activeProfileId || null,
                isDefault: Boolean(activeProfile?.isDefault)
            };
        }

        const sameNameProfile = getProfileByName(normalizedName);
        if (sameNameProfile) {
            return {
                existing: sameNameProfile,
                profileId: sameNameProfile.id || null,
                isDefault: Boolean(sameNameProfile?.isDefault)
            };
        }

        return {
            existing: null,
            profileId: null,
            isDefault: false
        };
    }

    function resolveProfileNameForSave(nameInput, selectedProfile, activeProfile) {
        return nameInput?.value.trim()
            || selectedProfile?.name?.trim()
            || activeProfile?.name?.trim()
            || "";
    }

    async function submitProfileUpsertRequest(saveTarget, name, applyToRuntime = false) {
        const response = await fetch("/api/tagging/profiles", {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify(buildProfileUpsertPayload({
                existing: saveTarget.existing,
                profileId: saveTarget.profileId,
                name,
                isDefault: saveTarget.isDefault,
                applyToRuntime
            }))
        });
        if (!response.ok) {
            throw new Error(await readApiErrorMessage(response));
        }

        const savedProfile = await response.json().catch(() => null);
        const savedProfileId = savedProfile?.id || savedProfile?.Id || saveTarget.profileId || null;
        return { savedProfile, savedProfileId };
    }

    function mergeSavedProfileIntoState(savedProfile, savedProfileId, name) {
        const nextProfiles = Array.isArray(state.profiles) ? [...state.profiles] : [];
        let replaceIndex = -1;
        if (savedProfileId) {
            replaceIndex = nextProfiles.findIndex((profile) => String(profile?.id || "").toLowerCase() === String(savedProfileId).toLowerCase());
        }
        if (replaceIndex < 0) {
            replaceIndex = nextProfiles.findIndex((profile) => String(profile?.name || "").toLowerCase() === name.toLowerCase());
        }

        if (savedProfile) {
            if (replaceIndex >= 0) {
                nextProfiles[replaceIndex] = savedProfile;
            } else {
                nextProfiles.push(savedProfile);
            }
        }

        state.profileSaveDirty = false;
        state.profiles = nextProfiles;
        renderProfileSelect();

        return (savedProfileId ? getProfileById(savedProfileId) : null)
            || state.profiles.find((profile) => String(profile?.name || "").toLowerCase() === name.toLowerCase())
            || null;
    }

    function reconcileSavedProfileUi(resolvedProfile, savedProfileId, name, nameInput, reconcileUi) {
        if (resolvedProfile && reconcileUi) {
            applyLoadedProfile(resolvedProfile);
            return;
        }

        if (resolvedProfile && savedProfileId) {
            setActiveProfileId(savedProfileId, { persist: true });
            if (nameInput && !nameInput.matches(":focus")) {
                nameInput.value = resolvedProfile.name || name;
            }
            return;
        }

        if (nameInput) {
            nameInput.value = name;
        }
    }

    async function upsertProfileFromUi(options = {}) {
        const { silent = false, requireActiveProfile = false, reconcileUi = true, applyToRuntime = false } = options;
        const nameInput = el("autotag-profile-name");
        const currentActive = getActiveProfile();
        const selected = getSelectedProfile();
        const name = resolveProfileNameForSave(nameInput, selected, currentActive);
        if (requireActiveProfile && !state.activeProfileId) {
            throw new Error("Select and load a profile first.");
        }
        if (!name) {
            throw new Error("Profile name is required.");
        }

        const saveTarget = resolveProfileSaveTarget(name, selected, currentActive);
        const { savedProfile, savedProfileId } = await submitProfileUpsertRequest(saveTarget, name, applyToRuntime);
        const resolvedProfile = mergeSavedProfileIntoState(savedProfile, savedProfileId, name);
        reconcileSavedProfileUi(resolvedProfile, savedProfileId, name, nameInput, reconcileUi);

        await initAutoTagDefaultsPanel();
        if (!silent) {
            showToast(`Profile "${name}" saved.`, "success");
        }
        return resolvedProfile;
    }

    async function saveProfile() {
        const name = el("autotag-profile-name")?.value?.trim() || "profile";
        try {
            await upsertProfileFromUi({ silent: false });
        } catch (error) {
            showToast(`Failed to save profile "${name}": ${error?.message || error}`, "error");
        }
    }

    function getSelectedProfile() {
        const select = el("autotag-profile-select");
        const id = select?.value;
        if (!id) {
            return null;
        }
        return getProfileById(id);
    }

    function getProfileByName(profileName) {
        const normalized = typeof profileName === "string" ? profileName.trim() : "";
        if (!normalized) {
            return null;
        }
        return state.profiles.find((profile) =>
            String(profile?.name || "").trim().toLowerCase() === normalized.toLowerCase()) || null;
    }

    async function promptForCopiedProfileName(profile) {
        const currentName = profile?.name?.trim() || "Profile";
        const suggestedName = `${currentName} Copy`;
        const ui = globalThis.DeezSpoTag?.ui;
        if (!ui || typeof ui.prompt !== "function") {
            throw new Error("The app modal prompt is unavailable.");
        }

        const nextName = await ui.prompt("Enter a name for the copied profile.", {
            title: "Copy Profile",
            placeholder: suggestedName,
            value: suggestedName,
            okText: "Copy Profile",
            cancelText: "Cancel",
            autocomplete: "off"
        });

        if (nextName === null) {
            return null;
        }

        return String(nextName).trim();
    }

    async function copyProfile() {
        try {
            const profile = getActiveProfile() || getSelectedProfile();
            if (!profile) {
                showToast("Load a profile before copying it.", "error");
                return;
            }

            const copiedName = await promptForCopiedProfileName(profile);
            if (copiedName === null) {
                return;
            }
            if (!copiedName) {
                showToast("Copied profile name is required.", "error");
                return;
            }
            if (copiedName.toLowerCase() === String(profile.name || "").trim().toLowerCase()) {
                showToast("Rename the copied profile before saving it.", "error");
                return;
            }
            if (getProfileByName(copiedName)) {
                showToast(`A profile named "${copiedName}" already exists.`, "error");
                return;
            }

            const response = await fetch(`/api/tagging/profiles/${encodeURIComponent(profile.id)}/copy`, {
                method: "POST",
                headers: { "Content-Type": "application/json" },
                body: JSON.stringify({ name: copiedName })
            });
            if (!response.ok) {
                throw new Error(await readApiErrorMessage(response));
            }

            const savedProfile = await response.json().catch(() => null);
            if (!savedProfile) {
                throw new Error("Profile copy returned no data.");
            }

            state.profiles = [...(Array.isArray(state.profiles) ? state.profiles : []), savedProfile];
            state.profileSaveDirty = false;
            renderProfileSelect();
            applyLoadedProfile(savedProfile);
            await initAutoTagDefaultsPanel();
            showToast(`Profile copied to "${copiedName}".`, "success");
        } catch (error) {
            showToast(`Failed to copy profile: ${error?.message || error}`, "error");
        }
    }

    function loadProfile(options = {}) {
        const { profileId = null, silent = false } = options;
        const profile = profileId ? getProfileById(profileId) : getSelectedProfile();
        if (!profile) {
            const select = el("autotag-profile-select");
            if (select && state.activeProfileId) {
                select.value = state.activeProfileId;
            }
            if (!silent) {
                showToast("Select a profile to load.", "error");
            }
            return false;
        }
        applyLoadedProfile(profile);
        if (!silent) {
            showToast(`Profile "${profile.name}" loaded.`, "success");
        }
        return true;
    }

    async function deleteProfile() {
        const profile = getSelectedProfile();
        if (!profile) {
            showToast("Select a profile to delete.", "error");
            return;
        }
        const confirmMessage = `Delete profile "${profile.name}"? Music folders assigned to this profile will be reassigned to the default profile.`;
        const confirmed = globalThis.DeezSpoTag?.ui?.confirm
            ? await globalThis.DeezSpoTag.ui.confirm(confirmMessage, { title: "Delete AutoTag Profile" })
            : globalThis.confirm(confirmMessage);
        if (!confirmed) {
            return;
        }
        const deletedActiveProfile = String(state.activeProfileId || "").toLowerCase() === String(profile.id || "").toLowerCase();
        const response = await fetch(`/api/tagging/profiles/${encodeURIComponent(profile.id)}`, {
            method: "DELETE"
        });
        if (!response.ok) {
            showToast("Failed to delete profile.", "error");
            return;
        }
        if (deletedActiveProfile) {
            setActiveProfileId(null);
        }
        await loadProfiles();
        await initAutoTagDefaultsPanel();
        if (deletedActiveProfile) {
            activateProfilesTab();
        }
        const nameInput = el("autotag-profile-name");
        if (nameInput && deletedActiveProfile) {
            nameInput.value = "";
        }
        showToast(`Profile "${profile.name}" deleted.`, "success");
    }

    function showToast(message, type = "info") {
        const safeType = ["success", "error", "warning", "info"].includes(type) ? type : "info";
        const toast = document.createElement("div");
        toast.className = `toast toast-${safeType}`;
        toast.textContent = message;
        document.body.appendChild(toast);
        setTimeout(() => toast.remove(), 3000);
    }

    function getTagActionToastMessage(action) {
        if (action === "enable") {
            return "All tags enabled.";
        }
        if (action === "disable") {
            return "All tags disabled.";
        }
        if (action === "toggle") {
            return "Tags toggled.";
        }
        return null;
    }

    function tryApplyTagAction(action, targetName) {
        const current = Array.isArray(state.config[targetName]) ? state.config[targetName] : [];
        const list = getTagListForTarget(targetName);
        if (action === "enable") {
            state.config[targetName] = list.map((t) => t.tag);
            return true;
        }
        if (action === "disable") {
            state.config[targetName] = [];
            return true;
        }
        if (action === "toggle") {
            state.config[targetName] = list.map((t) => t.tag).filter((tag) => !current.includes(tag));
            return true;
        }
        return false;
    }

    function handleTagsActionButton(target) {
        const action = target.dataset.tagsAction;
        const targetName = target.dataset.tagsTarget || "tags";
        if (!tryApplyTagAction(action, targetName)) {
            return;
        }

        syncEnhancementTagsWithEnrichment();
        loadConfigToUI();
        const toastMessage = getTagActionToastMessage(action);
        if (toastMessage) {
            showToast(toastMessage, "info");
        }
    }

    function setupAutoTagScrollRegion() {
        const shell = document.getElementById("autotagStickyShell");
        if (!shell) {
            return;
        }

        // autotag.css makes the tab content the only scroll region, directly
        // below the sticky shell, so overflow clipping enforces the divider
        // boundary on every painted frame. JS only has to keep the page
        // column sized to the viewport: record the shell's document top
        // (shared layout offsets above the page) for the height calculation.
        let scheduled = false;
        let lastTop = -1;
        const update = () => {
            scheduled = false;
            const top = Math.max(0, shell.getBoundingClientRect().top + window.scrollY);
            if (Math.abs(top - lastTop) > 0.01) {
                document.documentElement.style.setProperty("--autotag-page-top", `${top}px`);
                lastTop = top;
            }
        };
        const schedule = () => {
            if (!scheduled) {
                scheduled = true;
                requestAnimationFrame(update);
            }
        };

        update();
        window.addEventListener("resize", schedule, { passive: true });
        window.addEventListener("orientationchange", schedule, { passive: true });
        // The shared layout row above the page (profile menu) and wrapping
        // header actions can move the shell without a window resize.
        const observer = new ResizeObserver(schedule);
        observer.observe(shell);
        const layoutActions = document.querySelector(".layout-actions");
        if (layoutActions) {
            observer.observe(layoutActions);
        }
    }

    setupAutoTagScrollRegion();

    document.addEventListener("change", (event) => {
        const target = event.target;
        if (target instanceof HTMLInputElement || target instanceof HTMLSelectElement) {
            if (target.closest("#autotagTabsContent") && !target.closest("#autotag-folders-panel")) {
                updateConditionalSections();
            }
            if (target instanceof HTMLInputElement
                && target.type === "checkbox"
                && ["tags", "downloadTags", "gapFillTags", "overwriteTags"].includes(target.name)) {
                const sourceName = target.name === "gapFillTags" ? "gapFillTags" : "tags";
                const sharedTags = ["tags", "gapFillTags"].includes(target.name)
                    ? normalizeAutoTagSelectionList(getCheckedTags(sourceName))
                    : normalizeAutoTagSelectionList(getCheckedTags("tags"));
                state.config.tags = sharedTags;
                state.config.downloadTags = normalizeDownloadTags(getCheckedTags("downloadTags"));
                state.config.gapFillTags = sharedTags.slice();
                state.config.overwriteTags = normalizeOverwriteTags(getCheckedTags("overwriteTags"));
                syncEnhancementTagsWithEnrichment();
                renderTags("autotag-tags", state.config.tags || [], "tags");
                renderTags("gap-fill-tags", state.config.gapFillTags || [], "gapFillTags");
                renderTags("autotag-overwrite-tags", state.config.overwriteTags || [], "overwriteTags");
            }
        }
        if (event.isTrusted && isProfileAutoSaveTarget(event.target)) {
            scheduleProfileAutoSave();
        }
    });

    document.addEventListener("input", (event) => {
        if (event.isTrusted && isProfileAutoSaveTarget(event.target)) {
            scheduleProfileAutoSave();
        }
    });

    document.addEventListener("autotag:library-profile-settings-changed", () => {
        scheduleProfileAutoSave();
    });

    document.addEventListener("click", (event) => {
        const target = event.target;
        if (!(target instanceof HTMLElement)) {
            return;
        }

        if (target.matches("button[data-tags-action]")) {
            handleTagsActionButton(target);
        }
    });

    const viewStatusLink = document.querySelector('.autotag-actions a[href^="/Activities"]');
    if (viewStatusLink) {
        viewStatusLink.addEventListener("click", () => {
            showToast("Opening AutoTag status.", "info");
        });
    }

    el("autotag-start")?.addEventListener("click", startAutoTag);
    el("autotag-stop")?.addEventListener("click", stopAutoTag);
    el("autotag-reset")?.addEventListener("click", resetForm);
    el("autotag-save")?.addEventListener("click", savePreferences);
    el("autotag-profile-select")?.addEventListener("change", () => {
        const selectedProfile = getSelectedProfile();
        const nameInput = el("autotag-profile-name");
        const select = el("autotag-profile-select");
        if (!selectedProfile) {
            if (select && state.activeProfileId) {
                select.value = state.activeProfileId;
            }
            return;
        }
        if (nameInput && !nameInput.matches(":focus")) {
            nameInput.value = selectedProfile.name || "";
        }
        loadProfile({ profileId: selectedProfile.id, silent: true });
    });
    el("autotag-profile-save")?.addEventListener("click", saveProfile);
    el("autotag-profile-load")?.addEventListener("click", loadProfile);
    el("autotag-profile-copy")?.addEventListener("click", copyProfile);
    el("autotag-profile-delete")?.addEventListener("click", deleteProfile);
    el("runSidecars")?.addEventListener("click", runSidecars);
    el("runEnhancementGapFilling")?.addEventListener("click", runEnhancementGapFilling);
    el("runSelectedEnhancementSections")?.addEventListener("click", runSelectedEnhancementSections);
    el("runSelectedEnhancementSectionsRecent")?.addEventListener("click", runSelectedEnhancementSectionsOnRecentDownloads);

    // Conflicting sidecar toggles are mutually exclusive: at most one toggle of a pair
    // may be active. Enabling the other requires disabling the active one first — the
    // second enable is rejected here instead of being auto-switched.
    for (const pair of SIDECAR_EXCLUSIVE_TOGGLE_PAIRS) {
        const first = el(pair.firstId);
        const second = el(pair.secondId);
        if (!first || !second) {
            continue;
        }

        first.addEventListener("change", () => {
            if (first.checked && second.checked) {
                first.checked = false;
                showToast(`"${pair.secondLabel}" is active. Disable it before enabling "${pair.firstLabel}".`, "warning");
            }
        });
        second.addEventListener("change", () => {
            if (second.checked && first.checked) {
                second.checked = false;
                showToast(`"${pair.firstLabel}" is active. Disable it before enabling "${pair.secondLabel}".`, "warning");
            }
        });
    }

    el("enhancementRunScopeSelectAll")?.addEventListener("click", () => {
        for (const id of ENHANCEMENT_RUN_SECTION_IDS) {
            const box = el(ENHANCEMENT_SECTION_CHECKBOX_IDS[id]);
            if (box && !box.disabled) {
                box.checked = true;
            }
        }
        updateEnhancementRunScopeState();
    });
    el("enhancementRunScopeClear")?.addEventListener("click", () => {
        for (const id of ENHANCEMENT_RUN_SECTION_IDS) {
            const box = el(ENHANCEMENT_SECTION_CHECKBOX_IDS[id]);
            if (box) {
                box.checked = false;
            }
        }
        updateEnhancementRunScopeState();
    });
    for (const id of ENHANCEMENT_RUN_SECTION_IDS) {
        el(ENHANCEMENT_SECTION_CHECKBOX_IDS[id])?.addEventListener("change", updateEnhancementRunScopeState);
    }
    el("runFolderUniformity")?.addEventListener("click", runFolderUniformity);
    el("runEnhancementQualityChecks")?.addEventListener("click", runEnhancementQualityChecks);
    el("enhancementRenameSpotifyArtistFolders")?.addEventListener("change", () => {
        state.autoTagDefaultsDirty = true;
        setEnhancementStatus("folderUniformityStatus", "Enhancement profile settings have unsaved changes.");
        scheduleProfileAutoSave();
    });
    el("enhancementRecentDownloadWindowDays")?.addEventListener("input", (event) => {
        const field = event.currentTarget;
        if (field instanceof HTMLInputElement) {
            const previous = Number.parseInt(field.dataset.previousDays || "0", 10);
            const parsed = Number.parseInt(field.value, 10);
            if (Number.isFinite(parsed) && previous <= 0 && parsed > 0 && parsed < MIN_RECENT_DOWNLOAD_WINDOW_DAYS) {
                field.value = String(MIN_RECENT_DOWNLOAD_WINDOW_DAYS);
            } else if (Number.isFinite(parsed) && previous >= MIN_RECENT_DOWNLOAD_WINDOW_DAYS && parsed > 0 && parsed < MIN_RECENT_DOWNLOAD_WINDOW_DAYS) {
                field.value = "0";
            } else {
                field.value = String(normalizeRecentDownloadWindowDays(field.value));
            }
            field.dataset.previousDays = field.value;
        }
        state.autoTagDefaultsDirty = true;
        setEnhancementStatus("enhancementRecentDownloadWindowStatus", "Enhancement profile settings have unsaved changes.");
        scheduleProfileAutoSave();
    });
    el("enhancementRecentDownloadTime")?.addEventListener("change", () => {
        const field = el("enhancementRecentDownloadTime");
        if (field instanceof HTMLInputElement) {
            field.value = normalizeRecentDownloadEnhancementTime(field.value);
        }
        state.autoTagDefaultsDirty = true;
        setEnhancementStatus("enhancementRecentDownloadWindowStatus", "Enhancement profile settings have unsaved changes.");
        scheduleProfileAutoSave();
    });
    [
        "saveSquareAnimatedArtwork",
        "saveTallAnimatedArtwork",
        "animatedArtworkFormatMp4",
        "animatedArtworkFormatWebp",
        "animatedArtworkFormatGif"
    ].forEach((id) => {
        const field = el(id);
        if (field instanceof HTMLInputElement) {
            field.addEventListener("change", () => {
                ensureCustomDefaults();
                state.config.custom.itunes.animated_artwork = getAnimatedArtworkValue();
                state.autoTagDefaultsDirty = true;
                scheduleProfileAutoSave();
            });
        }
    });
    ["artworkFormatJpeg", "artworkFormatPng", "artworkFormatWebp"].forEach((id) => {
        el(id)?.addEventListener("change", () => {
            collectArtworkFormats(state.settingsCache?.localArtworkFormat || "jpg");
            state.autoTagDefaultsDirty = true;
            scheduleProfileAutoSave();
        });
    });
    el("artworkFormatAll")?.addEventListener("change", (event) => {
        const checked = event.currentTarget instanceof HTMLInputElement && event.currentTarget.checked;
        ["artworkFormatJpeg", "artworkFormatPng", "artworkFormatWebp"].forEach((id) => {
            const field = el(id);
            if (field instanceof HTMLInputElement) field.checked = checked;
        });
        const jpeg = el("artworkFormatJpeg");
        if (!checked && jpeg instanceof HTMLInputElement) jpeg.checked = true;
        collectArtworkFormats("jpg");
        state.autoTagDefaultsDirty = true;
        scheduleProfileAutoSave();
    });
    ["metadataSourceEngineEnabled", "metadataSourceDeezerEnabled", "metadataSourceSpotifyEnabled"].forEach((id) => {
        const field = el(id);
        if (field) {
            field.addEventListener("change", () => {
                enforceSingleDownloadSource(id);
                ensureEffectivePlatforms(state.config);
                renderPlatforms();
                refreshDownloadTagsForSource();
            });
        }
    });
    // Picking the manual enrichment destination must not reload the destination folder's tagging
    // profile. That reload re-rendered this whole form, including this select, straight from the
    // loaded profile's moveSuccessLibraryFolderId, so the pick was overwritten before the profile
    // auto-save could read it and the destination was never persisted. Every other folder picker
    // behaves this way. The run itself still switches to the destination folder's profile in
    // startAutoTag, which is where the choice actually matters.
    el("autotag-move-success-library")?.addEventListener("change", updateConditionalSections);
    ["createPlaylistFolder", "createArtistFolder", "createAlbumFolder"].forEach((id) => {
        const field = el(id);
        if (field) {
            field.addEventListener("change", updateFolderStructureVisibility);
        }
    });
    ["createCDFolder", "createStructurePlaylist", "createSingleFolder"].forEach((id) => {
        const field = el(id);
        if (field) {
            field.addEventListener("change", renderFolderStructurePreview);
        }
    });
    ["singleAlbumArtist"].forEach((id) => {
        const field = el(id);
        if (field) {
            field.addEventListener("change", syncMultiArtistHandlingState);
        }
    });
    [
        "playlistNameTemplate",
        "artistNameTemplate",
        "albumNameTemplate",
        "illegalCharacterReplacer",
        "autotag-trackname-template"
    ].forEach((id) => {
        const field = el(id);
        if (field) {
            field.addEventListener("input", renderFolderStructurePreview);
            field.addEventListener("change", renderFolderStructurePreview);
        }
    });
    updateFolderStructureVisibility();
    renderFolderStructurePreview();
    setupLyricsFallbackOrder();
    setupArtworkFallbackOrder();
    setupArtistArtworkFallbackOrder();
    setupArtworkFormatDropdown();
    setupFallbackSourceSelectors();
    setupDownloadTagsUi();
    setupTemplateVariableHelpers();
    globalThis.addEventListener("resize", refreshPlatformOptionsLayout, { passive: true });
    globalThis.addEventListener("orientationchange", refreshPlatformOptionsLayout, { passive: true });
    bindProfileTabNavigationGuards();
    bindEnhancementTabLastScanBanner();
    setActiveProfileId(loadStoredActiveProfileId(), { persist: false });
    restoreFolderUniformityStatusSnapshot();
    if (isEnhancementTabActive() && !getActiveFolderUniformityJobId()) {
        showFolderUniformityLastScanBanner();
    }
    // Start profile restore immediately so the last active profile is not blocked
    // behind unrelated startup fetches (platform catalog, folders, settings).
    const initialProfilesLoad = loadProfiles();

    Promise.all([loadPlatforms(), loadEnrichmentLibraryFolders(), loadLyricsSettings()]).then(async () => {
        const authData = await loadStoredAuth();
        mergeStoredAuth(state.config, authData);
        applyStoredPlatformAuthReadiness();
        const spotifyStatusRefresh = loadSpotifyStatus().finally(() => {
            // Keep Spotify auth checks off the profile-loading critical path, then
            // refresh only auth-dependent platform UI when the status call completes.
            renderPlatforms();
            updateDownloadSourceAvailability();
        });

        loadConfigToUI();
        enforceSingleDownloadSource();
        refreshDownloadTagsForSource();
        ensurePlatformCustomDefaults();
        await initialProfilesLoad;
        syncVocabularyDisclosureToGenreEnablement();
        await initAutoTagDefaultsPanel();
        await resumeFolderUniformityRunIfNeeded();
        const recoveredJobId = await resolveActiveAutoTagJobId();
        if (recoveredJobId && hasStatusUI()) {
            schedulePoll();
        }
        void spotifyStatusRefresh;
    });
})();
