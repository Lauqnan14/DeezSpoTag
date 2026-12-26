using DeezSpoTag.Core.Models;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Core.Models.Download;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Shared.Utils;
using DeezSpoTag.Services.Crypto;
using DeezSpoTag.Core.Utils;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Services.Utils;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.IO;
using TagLib;
using System.Globalization;
using System.Text.RegularExpressions;
using AtlLyricsInfo = ATL.LyricsInfo;
using AtlPictureInfo = ATL.PictureInfo;
using AtlTagType = ATL.AudioData.MetaDataIOFactory.TagType;
using AtlTrack = ATL.Track;

namespace DeezSpoTag.Services.Download.Utils;

/// <summary>
/// Consolidated audio processing utilities merging AudioTagger and BitrateSelector
/// EXACT PORT from deezspotag tagger.ts and getPreferredBitrate.ts
/// </summary>
public class AudioTagger
{
    private const string DefaultMultiArtistSeparator = "default";
    private const string UnknownArtist = "Unknown Artist";
    private const string UnknownValue = "Unknown";
    private const string NothingSeparator = "nothing";
    private const string AppleDigitalMasterTag = "APPLE_DIGITAL_MASTER";
    private const string ComposerRole = "composer";
    private const string CoverDescription = "cover";
    private const string LyricsUpperTag = "LYRICS";
    private const string LyricsSyncedTag = "LYRICS_SYNCED";
    private const string LengthUpperTag = "LENGTH";
    private const string PublisherUpperTag = "PUBLISHER";
    private const string ArtistsUpperTag = "ARTISTS";
    private const string DanceabilityTag = "DANCEABILITY";
    private const string EnergyTag = "ENERGY";
    private const string ValenceTag = "VALENCE";
    private const string AcousticnessTag = "ACOUSTICNESS";
    private const string InstrumentalnessTag = "INSTRUMENTALNESS";
    private const string SpeechinessTag = "SPEECHINESS";
    private const string LoudnessTag = "LOUDNESS";
    private const string TempoTag = "TEMPO";
    private const string LivenessTag = "LIVENESS";
    private const string TimeSignatureTag = "TIME_SIGNATURE";
    private const string BarcodeUpperTag = "BARCODE";
    private const string RecordingIdUpperTag = "RECORDINGID";
    private const string ArtistIdUpperTag = "ARTISTID";
    private const string AlbumArtistIdUpperTag = "ALBUMARTISTID";
    private const string ReleaseGroupIdUpperTag = "RELEASEGROUPID";
    private const string AlbumIdUpperTag = "ALBUMID";
    private const string ReleaseStatusUpperTag = "RELEASESTATUS";
    private const string ReleaseCountryUpperTag = "RELEASECOUNTRY";
    private const string MediaUpperTag = "MEDIA";
    private const string ReleaseTypeRawTag = "RELEASETYPE";
    private const string OriginalDateUpperTag = "ORIGINALDATE";
    private const string CatalogNumberUpperTag = "CATALOGNUMBER";
    private const string StyleUpperTag = "STYLE";
    private const string RemixerUpperTag = "REMIXER";
    private const string LanguageRawTag = "LANGUAGE";
    private const string TaggedDateTag = "1T_TAGGEDDATE";
    private const string ItunesAdvisoryTag = "ITUNESADVISORY";
    private const string ReplayGainRawTag = "REPLAYGAIN_TRACK_GAIN";
    private const string SourceUpperTag = "SOURCE";
    private const string SourceIdUpperTag = "SOURCEID";
    private const string WwwAudioFileTag = "WWWAUDIOFILE";
    private const string SpotifyTrackIdTag = "SPOTIFY_TRACK_ID";
    private const string DeezerTrackIdTag = "DEEZER_TRACK_ID";
    private const string AppleTrackIdTag = "APPLE_TRACK_ID";
    private const string RatingUpperTag = "RATING";
    private const string CompilationRecordType = "compile";
    private const string DeezerSource = "deezer";
    private const string SpotifySource = "spotify";
    private const string AppleSource = "apple";
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);
    private readonly ILogger<AudioTagger> _logger;
    private readonly DeezSpoTagSettingsService _settingsService;
    private IReadOnlyDictionary<string, string>? _genreAliasMap;
    private IReadOnlyList<string>? _genreBlockList;
    private Func<string, bool>? _genreIsAtomic;
    private IReadOnlyList<GenreSpellingConventionOption> _genreSpellingConventions = [];
    private bool _genreTagNormalizationEnabled;

    private static readonly HashSet<string> SupportedContributorRoles = new(StringComparer.Ordinal)
    {
        "AUTHOR",
        "ENGINEER",
        "MIXER",
        "PRODUCER",
        "WRITER",
        "COMPOSER"
    };
    private static readonly HashSet<string> Id3SupportedContributorRoles = new(StringComparer.Ordinal)
    {
        "author",
        "engineer",
        "mixer",
        "producer",
        "writer"
    };
    private static readonly string[] CompilationEnabledValue = { "1" };

    private static readonly HashSet<string> Id3LikeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".wav", ".aif", ".aiff"
    };

    private static readonly HashSet<string> XiphLikeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".flac", ".ogg", ".opus", ".oga"
    };

    private static readonly HashSet<string> Mp4LikeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4a", ".m4b"
    };
    private static readonly HashSet<string> Mp4AudioLibraryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".m4a", ".m4b"
    };
    private static readonly byte[][] Mp4AtmosCodecMarkers =
    [
        "ec-3"u8.ToArray(),
        "ac-3"u8.ToArray(),
        "dec3"u8.ToArray(),
        "dac3"u8.ToArray()
    ];
    private static readonly Regex LrcLineRegex = new(
        @"^\s*\[(\d{1,2}):(\d{2})(?:[.:](\d{1,3}))?\](.*)$",
        RegexOptions.Compiled,
        RegexTimeout);
    public AudioTagger(
        ILogger<AudioTagger> logger,
        DeezSpoTagSettingsService settingsService)
    {
        _logger = logger;
        _settingsService = settingsService;
    }

    /// <summary>
    /// Rewrites the track's artist credits, main/album artist names, and
    /// "feat." strings inside track titles so every user-defined alias
    /// becomes its preferred name before tags are written. Independent of
    /// enrichment settings: downloads always honor the alias preference.
    /// </summary>
    private static void ApplyArtistAliasPreference(DeezSpoTag.Core.Models.Track track)
    {
        try
        {
            if (track == null)
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(track.MainArtist?.Name))
            {
                track.MainArtist.Name = Library.ArtistAliasGateway.Resolve(track.MainArtist.Name);
            }

            if (!string.IsNullOrWhiteSpace(track.Album?.MainArtist?.Name))
            {
                track.Album.MainArtist.Name = Library.ArtistAliasGateway.Resolve(track.Album.MainArtist.Name);
            }

            foreach (var bucket in track.Artist.ToList())
            {
                track.Artist[bucket.Key] = bucket.Value
                    .Select(Library.ArtistAliasGateway.ResolveCredit)
                    .ToList();
            }

            track.Artists = track.Artists
                .Select(Library.ArtistAliasGateway.ResolveCredit)
                .ToList();

            track.ArtistString = Library.ArtistAliasGateway.ResolveCredit(track.ArtistString);
            track.ArtistsString = Library.ArtistAliasGateway.ResolveCredit(track.ArtistsString);
            track.MainArtistsString = Library.ArtistAliasGateway.ResolveCredit(track.MainArtistsString);
            track.FeatArtistsString = Library.ArtistAliasGateway.ResolveCredit(track.FeatArtistsString);
            track.FullArtistsString = Library.ArtistAliasGateway.ResolveCredit(track.FullArtistsString);

            if (!string.IsNullOrWhiteSpace(track.Title))
            {
                track.Title = Library.ArtistAliasGateway.ResolveTitleCredit(track.Title);
            }

            if (track.Album != null)
            {
                foreach (var bucket in track.Album.Artist.ToList())
                {
                    track.Album.Artist[bucket.Key] = bucket.Value
                        .Select(Library.ArtistAliasGateway.ResolveCredit)
                        .ToList();
                }

                track.Album.Artists = track.Album.Artists
                    .Select(Library.ArtistAliasGateway.ResolveCredit)
                    .ToList();
            }
        }
        catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex)
            || ex is TagLib.CorruptFileException or TagLib.UnsupportedFormatException or KeyNotFoundException)
        {
            // Alias resolution must never break tagging.
        }
    }

    private static string ResolvePrimaryAlbumArtist(DeezSpoTag.Core.Models.Track track)
    {
        if (!string.IsNullOrWhiteSpace(track.Album?.MainArtist?.Name))
        {
            return track.Album.MainArtist.Name;
        }

        var mainArtists = track.Artist.GetValueOrDefault("Main", new List<string>());
        if (mainArtists.Count > 0 && !string.IsNullOrWhiteSpace(mainArtists[0]))
        {
            return mainArtists[0];
        }

        if (!string.IsNullOrWhiteSpace(track.MainArtist?.Name))
        {
            return track.MainArtist.Name;
        }

        return UnknownArtist;
    }

    private string[] SanitizeGenres(IEnumerable<string>? values)
        => SanitizeMusicalValues(values);

    private string[] SanitizeStyles(IEnumerable<string>? values)
        => SanitizeMusicalValues(values);

    private string[] SanitizeMusicalValues(IEnumerable<string>? values)
    {
        var aliasMap = GetGenreAliasMap();
        var splitComposite = IsGenreTagNormalizationEnabled();
        return GenreTagAliasNormalizer.NormalizeExpandFilterAndDedupeValues(
                values,
                aliasMap,
                splitComposite,
                GetGenreBlockList(),
                _genreIsAtomic,
                _genreSpellingConventions)
            .ToArray();
    }

    private bool IsGenreTagNormalizationEnabled()
    {
        _ = GetGenreAliasMap();
        return _genreTagNormalizationEnabled;
    }

    private IReadOnlyDictionary<string, string> GetGenreAliasMap()
    {
        if (_genreAliasMap != null)
        {
            return _genreAliasMap;
        }

        // The preferences are Genre Intelligence's. Reading them through the
        // settings carrier keeps the block list and the toggle in step, which
        // reading the two separately used to risk.
        var normalization = _settingsService.LoadSettings().GenreNormalization;
        _genreTagNormalizationEnabled = normalization.Enabled;
        _genreBlockList = normalization.BlockList;
        _genreAliasMap = normalization.AliasMap;
        _genreIsAtomic = normalization.IsAtomic;
        _genreSpellingConventions = normalization.SpellingConventions;
        return _genreAliasMap;
    }

    private IReadOnlyList<string> GetGenreBlockList()
    {
        _ = GetGenreAliasMap();
        return _genreBlockList ?? GenreTagAliasNormalizer.DefaultBlockedGenres;
    }

    #region Audio Tagging (from AudioTagger)

    /// <summary>
    /// Tag track with metadata (exact port from deezspotag tagTrack function)
    /// </summary>
    public async Task TagTrackAsync(string extension, string writePath, DeezSpoTag.Core.Models.Track track, TagSettings tags)
    {
        await Library.ArtistAliasGateway.EnsureLoadedAsync();
        ApplyArtistAliasPreference(track);

        var finalPathExtension = Path.GetExtension(writePath);
        var normalizedExtension = string.Empty;
        if (!string.IsNullOrWhiteSpace(finalPathExtension))
        {
            normalizedExtension = finalPathExtension.Trim().ToLowerInvariant();
        }
        else if (!string.IsNullOrWhiteSpace(extension))
        {
            normalizedExtension = extension.Trim().ToLowerInvariant();
        }

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug(
                "Tagging track: {FilePath} with extension: {Extension}",
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(writePath),
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(normalizedExtension));
        }

        ApplyAlbumDateConsensus(writePath, track);

        const int maxAttempts = 5;
        const int delayMs = 200;

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                if (Id3LikeExtensions.Contains(normalizedExtension))
                {
                    await TagMP3Async(writePath, track, tags);
                }
                else if (XiphLikeExtensions.Contains(normalizedExtension))
                {
                    await TagFLACAsync(writePath, track, tags);
                }
                else if (Mp4LikeExtensions.Contains(normalizedExtension))
                {
                    await TagMP4Async(writePath, track, tags);
                }
                else
                {
                    await TagGenericAsync(writePath, track, tags);
                }

                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug("Successfully tagged track: {FilePath}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(writePath));                }
                return;
            }
            catch (IOException ex) when (attempt < maxAttempts)
            {
                _logger.LogWarning(ex, "Tagging failed (attempt {Attempt}/{MaxAttempts}) for {FilePath}, retrying", attempt, maxAttempts, DeezSpoTag.Core.Security.LogSanitizer.OneLine(writePath));
                await Task.Delay(delayMs);
            }
        }

        throw new IOException($"Tagging failed after {maxAttempts} attempts for {writePath}");
    }

    /// <summary>
    /// Tag track with metadata (Downloader compatibility method)
    /// </summary>
    public async Task TagTrackAsync(string writePath, DeezSpoTag.Core.Models.Track track, DeezSpoTagSettings settings)
    {
        // Determine extension from file path
        var extension = Path.GetExtension(writePath);

        // Use the existing method with the settings tags
        await TagTrackAsync(extension, writePath, track, settings.Tags);
    }

    /// <summary>
    /// Tag MP3 file (exact port from deezspotag tagID3 function)
    /// </summary>
    private async Task TagMP3Async(string path, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        try
        {
            using var file = TagLib.File.Create(path);
            var tag = file.GetTag(TagTypes.Id3v2, true);

            // Clear existing tags
            tag.Clear();

            ApplyMp3CoreMetadata(tag, track, save);
            ApplyMp3AdditionalMetadata(tag, track, save);
            ApplyMp3LyricsMetadata(tag, track, save);
            ApplyMp3ContributorMetadata(tag, track, save);
            ApplyMp3OwnershipAndCompilationMetadata(tag, track, save);
            ApplyMp3SourceMetadata(tag, track, save);
            ApplyMp3RatingMetadata(tag, track, save);

            if (save.Cover)
            {
                await AttachCoverArtAsync(tag, track.Album?.EmbeddedCoverPath, save);
            }

            file.Save();
            RemoveId3v1WhenDisabled(file, save);
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Successfully tagged MP3 file: {Path}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(path));            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException($"Failed to tag MP3 file: {path}", ex);
        }
    }

    private void ApplyMp3CoreMetadata(Tag tag, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        if (save.Title)
        {
            tag.Title = track.Title;
        }

        ApplyMp3PerformerTags(tag, track, save);

        if (save.Album)
        {
            tag.Album = track.Album?.Title;
        }

        if (save.AlbumArtist)
        {
            tag.AlbumArtists = new[] { ResolvePrimaryAlbumArtist(track) };
        }

        ApplyMp3TrackAndDiscMetadata(tag, track, save);
        ApplyMp3GenreYearAndDateMetadata(tag, track, save);
    }

    private void ApplyMp3PerformerTags(Tag tag, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        if (!save.Artist || track.Artists.Count == 0)
        {
            return;
        }

        if (save.MultiArtistSeparator == DefaultMultiArtistSeparator)
        {
            tag.Performers = track.Artists.ToArray();
            if (save.UseNullSeparator && tag is TagLib.Id3v2.Tag id3Tag)
            {
                var frame = TagLib.Id3v2.TextInformationFrame.Get(id3Tag, "TPE1", true);
                frame.TextEncoding = TagLib.StringType.UTF16;
                frame.Text = track.Artists.ToArray();
            }
            return;
        }

        tag.Performers = save.MultiArtistSeparator == NothingSeparator
            ? new[] { track.MainArtist?.Name ?? UnknownValue }
            : new[] { track.ArtistsString };

        if (save.Artists)
        {
            SetCustomFrame(tag, "TXXX", ArtistsUpperTag, ResolveMultiArtistValue(track, save), save);
        }
    }

    private static void ApplyMp3TrackAndDiscMetadata(Tag tag, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        if (save.TrackNumber && track.TrackNumber > 0)
        {
            tag.Track = (uint)track.TrackNumber;
            if (save.TrackTotal && track.Album?.TrackTotal > 0)
            {
                tag.TrackCount = (uint)track.Album.TrackTotal;
            }
        }

        if (save.DiscNumber && track.DiscNumber > 0)
        {
            tag.Disc = (uint)track.DiscNumber;
            var discTotal = track.Album?.DiscTotal;
            if (save.DiscTotal && discTotal is > 0)
            {
                tag.DiscCount = (uint)discTotal.Value;
            }
        }
    }

    private void ApplyMp3GenreYearAndDateMetadata(Tag tag, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        if (save.Genre && track.Album?.Genre is { Count: > 0 })
        {
            tag.Genres = SanitizeGenres(track.Album.Genre);
        }

        if (save.Year && !string.IsNullOrEmpty(track.Date.Year) && uint.TryParse(track.Date.Year, out var year))
        {
            tag.Year = year;
        }

        if (save.Date)
        {
            if (track.Date != null && track.Date.IsValid())
            {
                SetCustomFrame(tag, "TDRC", "", track.DateString, save);
            }

            if (track.Date != null)
            {
                var legacyDateString = $"{track.Date.Day}{track.Date.Month}";
                SetCustomFrame(tag, "TDAT", "", legacyDateString, save);
            }
        }
    }

    private void ApplyMp3AdditionalMetadata(Tag tag, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        SetId3FrameIf(tag, save.Length, "TLEN", "", (track.Duration * 1000).ToString(CultureInfo.InvariantCulture), save);
        SetId3FrameIf(tag, save.Bpm && track.Bpm > 0, "TBPM", "", track.Bpm.ToString(CultureInfo.InvariantCulture), save);
        SetId3FrameIf(tag, save.Key, "TKEY", "", track.Key, save);

        WriteMp3FeatureFrame(tag, save.Danceability, DanceabilityTag, track.Danceability, save);
        WriteMp3FeatureFrame(tag, save.Energy, EnergyTag, track.Energy, save);
        WriteMp3FeatureFrame(tag, save.Valence, ValenceTag, track.Valence, save);
        WriteMp3FeatureFrame(tag, save.Acousticness, AcousticnessTag, track.Acousticness, save);
        WriteMp3FeatureFrame(tag, save.Instrumentalness, InstrumentalnessTag, track.Instrumentalness, save);
        WriteMp3FeatureFrame(tag, save.Speechiness, SpeechinessTag, track.Speechiness, save);
        WriteMp3FeatureFrame(tag, save.Loudness, LoudnessTag, track.Loudness, save);
        WriteMp3FeatureFrame(tag, save.Tempo, TempoTag, track.Tempo, save);
        WriteMp3FeatureFrame(tag, save.Liveness, LivenessTag, track.Liveness, save);

        SetId3FrameIf(
            tag,
            save.TimeSignature && track.TimeSignature.HasValue,
            "TXXX",
            TimeSignatureTag,
            track.TimeSignature?.ToString(CultureInfo.InvariantCulture),
            save);
        SetId3FrameIf(tag, save.Label, "TPUB", "", track.Album?.Label, save);
        SetId3FrameIf(tag, save.Isrc, "TSRC", "", track.ISRC, save);
        SetId3FrameIf(tag, save.Barcode, "TXXX", BarcodeUpperTag, track.Album?.Barcode, save);
        SetId3FrameIf(tag, save.ReleaseType, "TXXX", ReleaseTypeRawTag, ResolveReleaseType(track), save);
        SetId3FrameIf(tag, save.ReleaseDate, "TDRC", "", ResolveReleaseDate(track), save);
        SetId3FrameIf(tag, save.PublishDate, "TDRL", "", ResolvePublishDate(track), save);
        SetId3FrameIf(tag, save.CatalogNumber, "TXXX", CatalogNumberUpperTag, track.CatalogNumber, save);
        SetId3FrameIf(tag, save.Version, "TIT3", "", track.TitleVersion, save);
        SetId3FrameIf(tag, save.Mood, "TMOO", "", track.Mood, save);
        SetId3FrameIf(tag, save.Activity, "TXXX", "ACTIVITY", track.Activity, save);
        SetId3FrameIf(tag, save.Language, "TXXX", LanguageRawTag, track.Language, save);
        WriteMp3ListFrame(tag, save.Style, "TXXX", StyleUpperTag, SanitizeStyles(track.Styles), save);
        WriteMp3ListFrame(tag, save.Remixer, "TPE4", "", track.Remixers, save);
        WriteMp3OtherTags(tag, track, save);
        SetId3FrameIf(tag, save.MetaTags, "TXXX", TaggedDateTag, BuildTaggedDate(), save);
        SetId3FrameIf(tag, save.Explicit, "TXXX", ItunesAdvisoryTag, track.Explicit ? "1" : "0", save);
        SetId3FrameIf(tag, save.ReplayGain, "TXXX", ReplayGainRawTag, track.ReplayGain, save);

        if (TryGetAppleDigitalMasterMarker(track, out var appleDigitalMasterMarker))
        {
            SetCustomFrame(tag, "TXXX", AppleDigitalMasterTag, appleDigitalMasterMarker, save);
        }
    }

    private void ApplyMp3LyricsMetadata(Tag tag, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        if (save.Lyrics && !string.IsNullOrEmpty(track.Lyrics?.Unsync))
        {
            SetLyricsFrame(tag, track.Lyrics.Unsync);
        }

        if (save.SyncedLyrics && track.Lyrics != null)
        {
            SetSyncedLyricsFrame(tag, track.Lyrics);
        }
    }

    private void ApplyMp3ContributorMetadata(Tag tag, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        if ((!save.InvolvedPeople && !save.Composer) || track.Contributors.Count == 0)
        {
            return;
        }

        var involvedPeople = new List<string>();
        foreach (var contributor in track.Contributors)
        {
            var role = contributor.Key;
            if (Id3SupportedContributorRoles.Contains(role) && contributor.Value is List<string> people)
            {
                foreach (var person in people)
                {
                    involvedPeople.Add($"{role}:{person}");
                }

                continue;
            }

            if (role == ComposerRole && save.Composer && contributor.Value is List<string> composers)
            {
                SetCustomFrame(tag, "TCOM", "", string.Join(", ", composers), save);
            }
        }

        if (save.InvolvedPeople && involvedPeople.Count > 0)
        {
            SetCustomFrame(tag, "TXXX", "INVOLVEDPEOPLE", string.Join("; ", involvedPeople), save);
        }
    }

    private void ApplyMp3OwnershipAndCompilationMetadata(Tag tag, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        SetId3FrameIf(tag, save.Copyright, "TCOP", "", track.Copyright, save);

        if ((save.SavePlaylistAsCompilation && track.Playlist != null) || track.Album?.RecordType == CompilationRecordType)
        {
            SetCustomFrame(tag, "TCMP", "", "1", save);
        }
    }

    private void ApplyMp3SourceMetadata(Tag tag, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        var sourceId = ResolveSourceId(track);
        if (save.Source)
        {
            SetCustomFrame(tag, "TXXX", SourceUpperTag, ResolveSourceName(track), save);
            if (!string.IsNullOrWhiteSpace(sourceId))
            {
                SetCustomFrame(tag, "TXXX", SourceIdUpperTag, sourceId, save);
            }
        }

        SetId3FrameIf(tag, save.Url, "TXXX", WwwAudioFileTag, ResolveTrackUrl(track), save);
        ApplyMp3IdentifierMetadata(tag, track, sourceId, save);
    }

    private void ApplyMp3IdentifierMetadata(Tag tag, DeezSpoTag.Core.Models.Track track, string sourceId, TagSettings save)
    {
        if (save.TrackId)
        {
            if (!string.IsNullOrWhiteSpace(sourceId))
            {
                SetCustomFrame(tag, "TXXX", $"{ResolveSourceTagPrefix(track)}_TRACK_ID", sourceId, save);
            }

            SetCustomFrameIfPresent(tag, "TXXX", SpotifyTrackIdTag, ResolveSpotifyTrackId(track), save);
            SetCustomFrameIfPresent(tag, "TXXX", DeezerTrackIdTag, ResolveDeezerTrackId(track), save);
            SetCustomFrameIfPresent(tag, "TXXX", AppleTrackIdTag, ResolveAppleTrackId(track), save);
        }

        if (save.ReleaseId)
        {
            var releaseId = ResolveReleaseId(track);
            if (!string.IsNullOrWhiteSpace(releaseId))
            {
                SetCustomFrame(tag, "TXXX", $"{ResolveSourceTagPrefix(track)}_RELEASE_ID", releaseId, save);
            }
        }

        SetCustomFrameIfPresent(tag, "TXXX", RecordingIdUpperTag, save.RecordingId ? ResolveRecordingId(track) : null, save);
        SetCustomFrameIfPresent(tag, "TXXX", ArtistIdUpperTag, save.ArtistId ? ResolveArtistId(track) : null, save);
        SetCustomFrameIfPresent(tag, "TXXX", AlbumArtistIdUpperTag, save.AlbumArtistId ? ResolveAlbumArtistId(track) : null, save);
        SetCustomFrameIfPresent(tag, "TXXX", ReleaseGroupIdUpperTag, save.ReleaseGroupId ? ResolveReleaseGroupId() : null, save);
        SetCustomFrameIfPresent(tag, "TXXX", AlbumIdUpperTag, save.AlbumId ? ResolveAlbumId(track) : null, save);
        SetCustomFrameIfPresent(tag, "TXXX", ReleaseStatusUpperTag, save.ReleaseStatus ? ResolveReleaseStatus() : null, save);
        SetCustomFrameIfPresent(tag, "TXXX", ReleaseCountryUpperTag, save.ReleaseCountry ? ResolveReleaseCountry() : null, save);
        SetCustomFrameIfPresent(tag, "TXXX", MediaUpperTag, save.Media ? ResolveMedia() : null, save);
    }

    private void ApplyMp3RatingMetadata(Tag tag, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        if (!save.Rating || track.Rank <= 0)
        {
            return;
        }

        var rank = Math.Round(track.Rank / 10000.0);
        SetCustomFrame(tag, "TXXX", "RATING", rank.ToString(CultureInfo.InvariantCulture), save);
    }

    private static void RemoveId3v1WhenDisabled(TagLib.File file, TagSettings save)
    {
        if (save.SaveID3v1)
        {
            return;
        }

        file.RemoveTags(TagTypes.Id3v1);
        file.Save();
    }

    private void WriteMp3FeatureFrame(Tag tag, bool enabled, string description, double? value, TagSettings save)
    {
        if (!enabled || !value.HasValue)
        {
            return;
        }

        SetCustomFrame(tag, "TXXX", description, FormatAudioFeature(value.Value), save);
    }

    private void WriteMp3ListFrame(
        Tag tag,
        bool enabled,
        string frameId,
        string description,
        IReadOnlyCollection<string>? values,
        TagSettings save)
    {
        if (!enabled || values == null || values.Count == 0)
        {
            return;
        }

        var value = string.Join("; ", values.Where(static item => !string.IsNullOrWhiteSpace(item)));
        SetId3FrameIf(tag, true, frameId, description, value, save);
    }

    private IEnumerable<string> NormalizeOtherTagValues(string key, IEnumerable<string> values)
        => GenreTagFieldNames.IsGenreOrStyle(key) ? SanitizeMusicalValues(values) : values;

    private void WriteMp3OtherTags(Tag tag, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        if (!save.OtherTags || track.OtherTags.Count == 0)
        {
            return;
        }

        foreach (var pair in track.OtherTags)
        {
            var value = string.Join("; ", NormalizeOtherTagValues(pair.Key, pair.Value)
                .Where(static item => !string.IsNullOrWhiteSpace(item)));
            SetId3FrameIf(tag, true, "TXXX", pair.Key, value, save);
        }
    }

    private void SetId3FrameIf(
        Tag tag,
        bool condition,
        string frameId,
        string description,
        string? value,
        TagSettings save)
    {
        if (condition && !string.IsNullOrWhiteSpace(value))
        {
            SetCustomFrame(tag, frameId, description, value, save);
        }
    }

    /// <summary>
    /// Tag FLAC file (exact port from deezspotag tagFLAC function)
    /// </summary>
    private async Task TagFLACAsync(string path, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        try
        {
            using var file = TagLib.File.Create(path);
            var tag = file.GetTag(TagTypes.Xiph, true);

            // Clear existing tags
            tag.Clear();

            ApplyFlacCoreMetadata(tag, track, save);
            ApplyFlacAdditionalMetadata(tag, track, save);
            ApplyFlacContributorMetadata(tag, track, save);
            ApplyFlacOwnershipAndCompilationMetadata(tag, track, save);
            ApplyFlacSourceMetadata(tag, track, save);
            ApplyFlacRatingMetadata(tag, track, save);

            if (save.Cover)
            {
                await AttachCoverArtAsync(file.Tag, track.Album?.EmbeddedCoverPath, save);
            }

            file.Save();
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Successfully tagged FLAC file: {Path}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(path));            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException($"Failed to tag FLAC file: {path}", ex);
        }
    }

    /// <summary>
    /// Tag MP4 file (implementation for MP4/M4A files)
    /// </summary>
    private async Task TagMP4Async(string path, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        await TagMP4WithAtlAsync(path, track, save);
        if (!VerifyMp4TagPersistence(path, track, save))
        {
            throw new IOException($"MP4 tag verification failed for {path}");
        }

        if (_logger.IsEnabled(LogLevel.Information))
        {
            _logger.LogInformation("Successfully tagged MP4 file with ATL: {Path}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(path));
        }
    }

    private async Task TagMP4WithAtlAsync(string path, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        try
        {
            NormalizeMp4AudioLibraryContainer(path);
            EnsureAtlWritableMp4Container(path);
            ClearAtlNativeTags(path);
            var file = new AtlTrack(path);

            ApplyAtlMp4CoreMetadata(file, track, save);
            ApplyAtlMp4AdditionalMetadata(file, track, save);
            ApplyAtlMp4ContributorMetadata(file, track, save);
            ApplyAtlMp4OwnershipAndCompilationMetadata(file, track, save);
            ApplyAtlMp4SourceMetadata(file, track, save);
            ApplyAtlMp4RatingMetadata(file, track, save);
            ApplyAtlMp4CompatibilityAliases(file, track, save);

            if (save.Cover)
            {
                await AttachAtlCoverArtAsync(file, track.Album?.EmbeddedCoverPath);
            }

            if (!await file.SaveAsync(AtlTagType.NATIVE))
            {
                throw new IOException("ATL returned false while saving MP4 tags.");
            }

            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Successfully tagged MP4 file with ATL: {Path}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(path));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException($"Failed to tag MP4 file with ATL: {path}", ex);
        }
    }

    private void ClearAtlNativeTags(string path)
    {
        try
        {
            var file = new AtlTrack(path);
            if (!file.Remove(AtlTagType.NATIVE) && _logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("ATL did not remove existing native MP4 tags before retagging: {Path}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(path));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Unable to clear existing native MP4 tags before retagging: {Path}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(path));
            }
        }
    }

    private void EnsureAtlWritableMp4Container(string path)
    {
        if (!TryReadAtlDuration(path, out var duration) || duration >= 0)
        {
            return;
        }

        _logger.LogWarning(
            "ATL reported invalid MP4 duration {Duration} for {Path}; remuxing container before tagging.",
            duration,
            DeezSpoTag.Core.Security.LogSanitizer.OneLine(path));

        RemuxMp4ContainerForTagging(
            path,
            mapAllStreams: true,
            outputFormat: "mp4",
            tempExtension: ".mp4");

        if (TryReadAtlDuration(path, out var repairedDuration) && repairedDuration < 0)
        {
            throw new IOException($"MP4 container remux did not repair ATL duration for {path}.");
        }
    }

    private void NormalizeMp4AudioLibraryContainer(string path)
    {
        if (!Mp4AudioLibraryExtensions.Contains(Path.GetExtension(path))
            || !HasTopLevelMp4Box(path, "moof"))
        {
            return;
        }

        var isAtmosContainer = HasMp4AudioCodecMarker(path, Mp4AtmosCodecMarkers);
        RemuxMp4ContainerForTagging(
            path,
            mapAllStreams: false,
            outputFormat: isAtmosContainer ? "mp4" : "ipod",
            tempExtension: ".m4a");

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug("Normalized fragmented MP4 audio container before tagging: {Path}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(path));
        }
    }

    private static bool HasMp4AudioCodecMarker(string path, byte[][] codecMarkers)
    {
        if (string.IsNullOrWhiteSpace(path) || codecMarkers.Length == 0)
        {
            return false;
        }

        try
        {
            using var stream = System.IO.File.OpenRead(path);
            var readLength = (int)Math.Min(stream.Length, 1024 * 1024);
            if (readLength <= 0)
            {
                return false;
            }

            var buffer = new byte[readLength];
            var bytesRead = stream.Read(buffer, 0, buffer.Length);
            return codecMarkers.Any(marker => ContainsMarker(buffer, bytesRead, marker));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    private static bool ContainsMarker(byte[] buffer, int bytesRead, byte[] marker)
        => buffer.AsSpan(0, bytesRead).IndexOf(marker) >= 0;

    private static bool HasTopLevelMp4Box(string path, string boxType)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(boxType) || boxType.Length != 4)
        {
            return false;
        }

        try
        {
            using var stream = System.IO.File.OpenRead(path);
            Span<byte> header = stackalloc byte[16];
            while (stream.Position + 8 <= stream.Length)
            {
                var boxStart = stream.Position;
                if (stream.Read(header[..8]) != 8)
                {
                    return false;
                }

                var currentType = System.Text.Encoding.ASCII.GetString(header[4..8]);
                var boxSize = ReadMp4BoxSize(stream, boxStart, header);

                if (string.Equals(currentType, boxType, StringComparison.Ordinal))
                {
                    return true;
                }

                if (boxSize < 8)
                {
                    return false;
                }

                var nextBoxPosition = boxStart + (long)boxSize;
                if (nextBoxPosition <= stream.Position || nextBoxPosition > stream.Length)
                {
                    return false;
                }

                stream.Position = nextBoxPosition;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }

        return false;
    }

    private static ulong ReadMp4BoxSize(Stream stream, long boxStart, Span<byte> header)
    {
        var size = ReadUInt32BigEndian(header[..4]);
        if (size == 1)
        {
            return stream.Read(header[..8]) == 8
                ? ReadUInt64BigEndian(header[..8])
                : 0;
        }

        return size == 0
            ? (ulong)(stream.Length - boxStart)
            : size;
    }

    private static uint ReadUInt32BigEndian(ReadOnlySpan<byte> value)
        => ((uint)value[0] << 24)
            | ((uint)value[1] << 16)
            | ((uint)value[2] << 8)
            | value[3];

    private static ulong ReadUInt64BigEndian(ReadOnlySpan<byte> value)
        => ((ulong)ReadUInt32BigEndian(value[..4]) << 32)
            | ReadUInt32BigEndian(value[4..8]);

    private static bool TryReadAtlDuration(string path, out double duration)
    {
        duration = 0;
        try
        {
            duration = new AtlTrack(path).Duration;
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    private static void RemuxMp4ContainerForTagging(
        string path,
        bool mapAllStreams,
        string outputFormat,
        string tempExtension)
    {
        var directory = Path.GetDirectoryName(path);
        var tempPath = Path.Join(
            string.IsNullOrWhiteSpace(directory) ? Path.GetTempPath() : directory,
            $".{Path.GetFileNameWithoutExtension(path)}.{Guid.NewGuid():N}.remux{tempExtension}");

        try
        {
            var ffmpegPath = ExternalToolResolver.ResolveFfmpegPath()
                ?? throw new InvalidOperationException("ffmpeg executable not found. Install ffmpeg or set DEEZSPOTAG_FFMPEG_PATH.");
            var startInfo = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("-hide_banner");
            startInfo.ArgumentList.Add("-nostdin");
            startInfo.ArgumentList.Add("-y");
            startInfo.ArgumentList.Add("-i");
            startInfo.ArgumentList.Add(path);
            startInfo.ArgumentList.Add("-map");
            startInfo.ArgumentList.Add(mapAllStreams ? "0" : "0:a:0");
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add("copy");
            startInfo.ArgumentList.Add("-movflags");
            startInfo.ArgumentList.Add("+faststart");
            startInfo.ArgumentList.Add("-f");
            startInfo.ArgumentList.Add(outputFormat);
            startInfo.ArgumentList.Add(tempPath);

            using var process = Process.Start(startInfo)
                ?? throw new IOException("Failed to start ffmpeg for MP4 container remux.");
            var stderr = process.StandardError.ReadToEnd();
            if (!process.WaitForExit(30000))
            {
                TryKillProcess(process);
                throw new IOException("ffmpeg timed out while remuxing MP4 container for tagging.");
            }

            if (process.ExitCode != 0 || !System.IO.File.Exists(tempPath) || new FileInfo(tempPath).Length == 0)
            {
                throw new IOException($"ffmpeg remux failed before MP4 tagging: {stderr.Trim()}");
            }

            System.IO.File.Copy(tempPath, path, overwrite: true);
        }
        finally
        {
            try
            {
                if (System.IO.File.Exists(tempPath))
                {
                    System.IO.File.Delete(tempPath);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // best effort cleanup
            }
        }
    }

    private static void TryKillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // best effort timeout cleanup
        }
    }

    private void ApplyFlacCoreMetadata(Tag tag, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        if (save.Title)
        {
            tag.Title = track.Title;
        }

        ApplyFlacOrMp4PerformerTags(tag, track, save, values => SetVorbisComment(tag, ArtistsUpperTag, values));

        if (save.Album)
        {
            tag.Album = track.Album?.Title;
        }

        ApplyCommonAlbumArtistAndSequenceTags(tag, track, save);

        if (save.Genre && track.Album?.Genre is { Count: > 0 })
        {
            tag.Genres = SanitizeGenres(track.Album.Genre);
        }

        if (save.Date)
        {
            SetVorbisComment(tag, "DATE", new[] { track.DateString });
        }
        else
        {
            SetVorbisCommentIf(tag, save.Year, "DATE", track.Date?.Year);
        }
    }

    private void ApplyFlacAdditionalMetadata(Tag tag, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        SetVorbisCommentIf(tag, save.Length, LengthUpperTag, (track.Duration * 1000).ToString(CultureInfo.InvariantCulture));
        SetVorbisCommentIf(tag, save.Bpm && track.Bpm > 0, "BPM", track.Bpm.ToString(CultureInfo.InvariantCulture));
        SetVorbisCommentIf(tag, save.Key, "INITIALKEY", track.Key);
        SetVorbisCommentIf(tag, save.Danceability && track.Danceability.HasValue, DanceabilityTag, FormatAudioFeature(track.Danceability ?? 0));
        SetVorbisCommentIf(tag, save.Energy && track.Energy.HasValue, EnergyTag, FormatAudioFeature(track.Energy ?? 0));
        SetVorbisCommentIf(tag, save.Valence && track.Valence.HasValue, ValenceTag, FormatAudioFeature(track.Valence ?? 0));
        SetVorbisCommentIf(tag, save.Acousticness && track.Acousticness.HasValue, AcousticnessTag, FormatAudioFeature(track.Acousticness ?? 0));
        SetVorbisCommentIf(tag, save.Instrumentalness && track.Instrumentalness.HasValue, InstrumentalnessTag, FormatAudioFeature(track.Instrumentalness ?? 0));
        SetVorbisCommentIf(tag, save.Speechiness && track.Speechiness.HasValue, SpeechinessTag, FormatAudioFeature(track.Speechiness ?? 0));
        SetVorbisCommentIf(tag, save.Loudness && track.Loudness.HasValue, LoudnessTag, FormatAudioFeature(track.Loudness ?? 0));
        SetVorbisCommentIf(tag, save.Tempo && track.Tempo.HasValue, TempoTag, FormatAudioFeature(track.Tempo ?? 0));
        SetVorbisCommentIf(
            tag,
            save.TimeSignature && track.TimeSignature.HasValue,
            TimeSignatureTag,
            track.TimeSignature?.ToString(CultureInfo.InvariantCulture));
        SetVorbisCommentIf(tag, save.Liveness && track.Liveness.HasValue, LivenessTag, FormatAudioFeature(track.Liveness ?? 0));
        SetVorbisCommentIf(tag, save.Label, PublisherUpperTag, track.Album?.Label);
        SetVorbisCommentIf(tag, save.Isrc, "ISRC", track.ISRC);
        SetVorbisCommentIf(tag, save.Barcode, BarcodeUpperTag, track.Album?.Barcode);
        SetVorbisCommentIf(tag, save.ReleaseType, ReleaseTypeRawTag, ResolveReleaseType(track));
        SetVorbisCommentIf(tag, save.ReleaseDate, "DATE", ResolveReleaseDate(track));
        SetVorbisCommentIf(tag, save.PublishDate, OriginalDateUpperTag, ResolvePublishDate(track));
        SetVorbisCommentIf(tag, save.CatalogNumber, CatalogNumberUpperTag, track.CatalogNumber);
        SetVorbisCommentIf(tag, save.Version, "SUBTITLE", track.TitleVersion);
        SetVorbisCommentIf(tag, save.Mood, "MOOD", track.Mood);
        SetVorbisCommentIf(tag, save.Activity, "ACTIVITY", track.Activity);
        SetVorbisCommentIf(tag, save.Language, LanguageRawTag, track.Language);
        SetVorbisCommentListIf(tag, save.Style, StyleUpperTag, SanitizeStyles(track.Styles));
        SetVorbisCommentListIf(tag, save.Remixer, RemixerUpperTag, track.Remixers);
        WriteVorbisOtherTags(tag, track, save);
        SetVorbisCommentIf(tag, save.MetaTags, TaggedDateTag, BuildTaggedDate());
        SetVorbisCommentIf(tag, save.Explicit, ItunesAdvisoryTag, track.Explicit ? "1" : "0");
        SetVorbisCommentIf(tag, save.ReplayGain, ReplayGainRawTag, track.ReplayGain);

        if (TryGetAppleDigitalMasterMarker(track, out var appleDigitalMasterMarker))
        {
            SetVorbisComment(tag, AppleDigitalMasterTag, new[] { appleDigitalMasterMarker });
        }

        SetVorbisCommentIf(tag, save.Lyrics, LyricsUpperTag, track.Lyrics?.Unsync);
        if (save.SyncedLyrics && TryGetSyncedLyricsText(track.Lyrics, out var syncedLyricsText))
        {
            SetVorbisComment(tag, LyricsSyncedTag, new[] { syncedLyricsText });
        }
    }

    private void ApplyFlacContributorMetadata(Tag tag, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        if (track.Contributors.Count == 0)
        {
            return;
        }

        foreach (var contributor in track.Contributors)
        {
            var role = contributor.Key.ToUpperInvariant();
            if (SupportedContributorRoles.Contains(role)
                && ShouldWriteContributorRole(save, role)
                && contributor.Value is List<string> people)
            {
                SetVorbisComment(tag, role, people);
                continue;
            }

            if (role == "MUSICPUBLISHER"
                && save.InvolvedPeople
                && contributor.Value is List<string> publishers)
            {
                SetVorbisComment(tag, "ORGANIZATION", publishers);
            }
        }
    }

    private void ApplyFlacOwnershipAndCompilationMetadata(Tag tag, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        SetVorbisCommentIf(tag, save.Copyright, "COPYRIGHT", track.Copyright);

        if ((save.SavePlaylistAsCompilation && track.Playlist != null) || track.Album?.RecordType == CompilationRecordType)
        {
            SetVorbisComment(tag, "COMPILATION", CompilationEnabledValue);
        }
    }

    private void ApplyFlacSourceMetadata(Tag tag, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        var sourceId = ResolveSourceId(track);
        if (save.Source)
        {
            SetVorbisComment(tag, SourceUpperTag, new[] { ResolveSourceName(track) });
            if (!string.IsNullOrWhiteSpace(sourceId))
            {
                SetVorbisComment(tag, SourceIdUpperTag, new[] { sourceId });
            }
        }

        SetVorbisCommentIf(tag, save.Url, WwwAudioFileTag, ResolveTrackUrl(track));

        if (save.TrackId)
        {
            if (!string.IsNullOrWhiteSpace(sourceId))
            {
                SetVorbisComment(tag, $"{ResolveSourceTagPrefix(track)}_TRACK_ID", new[] { sourceId });
            }

            SetVorbisCommentIf(tag, true, SpotifyTrackIdTag, ResolveSpotifyTrackId(track));
            SetVorbisCommentIf(tag, true, DeezerTrackIdTag, ResolveDeezerTrackId(track));
            SetVorbisCommentIf(tag, true, AppleTrackIdTag, ResolveAppleTrackId(track));
        }

        if (save.ReleaseId)
        {
            var releaseId = ResolveReleaseId(track);
            if (!string.IsNullOrWhiteSpace(releaseId))
            {
                SetVorbisComment(tag, $"{ResolveSourceTagPrefix(track)}_RELEASE_ID", new[] { releaseId });
            }
        }

        SetVorbisCommentIf(tag, save.RecordingId, RecordingIdUpperTag, ResolveRecordingId(track));
        SetVorbisCommentIf(tag, save.ArtistId, ArtistIdUpperTag, ResolveArtistId(track));
        SetVorbisCommentIf(tag, save.AlbumArtistId, AlbumArtistIdUpperTag, ResolveAlbumArtistId(track));
        SetVorbisCommentIf(tag, save.ReleaseGroupId, ReleaseGroupIdUpperTag, ResolveReleaseGroupId());
        SetVorbisCommentIf(tag, save.AlbumId, AlbumIdUpperTag, ResolveAlbumId(track));
        SetVorbisCommentIf(tag, save.ReleaseStatus, ReleaseStatusUpperTag, ResolveReleaseStatus());
        SetVorbisCommentIf(tag, save.ReleaseCountry, ReleaseCountryUpperTag, ResolveReleaseCountry());
        SetVorbisCommentIf(tag, save.Media, MediaUpperTag, ResolveMedia());
    }

    private void ApplyFlacRatingMetadata(Tag tag, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        if (!save.Rating || track.Rank <= 0)
        {
            return;
        }

        var rank = Math.Round(track.Rank / 10000.0);
        SetVorbisComment(tag, RatingUpperTag, new[] { rank.ToString(CultureInfo.InvariantCulture) });
    }

    private void ApplyAtlMp4CoreMetadata(AtlTrack file, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        if (save.Title)
        {
            file.Title = track.Title;
        }

        if (save.Artist && (track.Artists.Count > 0 || !string.IsNullOrWhiteSpace(track.MainArtist?.Name)))
        {
            file.Artist = ResolveAtlArtistValue(track, save);
            if (save.Artists)
            {
                SetAtlAdditionalField(file, ArtistsUpperTag, ResolveMultiArtistValue(track, save));
            }
        }

        if (save.Album)
        {
            file.Album = track.Album?.Title ?? string.Empty;
        }

        ApplyAtlAlbumArtistAndSequenceTags(file, track, save);

        if (save.Genre && track.Album?.Genre is { Count: > 0 })
        {
            file.Genre = string.Join("; ", SanitizeGenres(track.Album.Genre));
        }

        if (save.Year && TryResolveMp4Year(track.Date, out var year))
        {
            file.Year = year;
        }

        if (save.Date && track.Date != null && track.Date.IsValid())
        {
            SetAtlAdditionalField(file, "DATE", track.DateString);
        }
    }

    private void ApplyAtlMp4AdditionalMetadata(AtlTrack file, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        ApplyAtlMp4AudioFeatures(file, track, save);
        ApplyAtlMp4IdentityMetadata(file, track, save);
        ApplyAtlLyricsMetadata(file, track, save);
    }

    private static void ApplyAtlMp4AudioFeatures(AtlTrack file, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        SetAtlAdditionalFieldIf(file, save.Length, LengthUpperTag, (track.Duration * 1000).ToString(CultureInfo.InvariantCulture));
        if (save.Bpm && track.Bpm > 0)
        {
            file.BPM = (float)track.Bpm;
            SetAtlAdditionalField(file, "BPM", track.Bpm.ToString(CultureInfo.InvariantCulture));
        }

        SetAtlAdditionalFieldIf(file, save.Key, "initialkey", track.Key);
        SetAtlAdditionalFieldIf(file, save.Danceability && track.Danceability.HasValue, DanceabilityTag, FormatAudioFeature(track.Danceability ?? 0));
        SetAtlAdditionalFieldIf(file, save.Energy && track.Energy.HasValue, EnergyTag, FormatAudioFeature(track.Energy ?? 0));
        SetAtlAdditionalFieldIf(file, save.Valence && track.Valence.HasValue, ValenceTag, FormatAudioFeature(track.Valence ?? 0));
        SetAtlAdditionalFieldIf(file, save.Acousticness && track.Acousticness.HasValue, AcousticnessTag, FormatAudioFeature(track.Acousticness ?? 0));
        SetAtlAdditionalFieldIf(file, save.Instrumentalness && track.Instrumentalness.HasValue, InstrumentalnessTag, FormatAudioFeature(track.Instrumentalness ?? 0));
        SetAtlAdditionalFieldIf(file, save.Speechiness && track.Speechiness.HasValue, SpeechinessTag, FormatAudioFeature(track.Speechiness ?? 0));
        SetAtlAdditionalFieldIf(file, save.Loudness && track.Loudness.HasValue, LoudnessTag, FormatAudioFeature(track.Loudness ?? 0));
        SetAtlAdditionalFieldIf(file, save.Tempo && track.Tempo.HasValue, TempoTag, FormatAudioFeature(track.Tempo ?? 0));
        SetAtlAdditionalFieldIf(file, save.TimeSignature && track.TimeSignature.HasValue, TimeSignatureTag, track.TimeSignature?.ToString(CultureInfo.InvariantCulture));
        SetAtlAdditionalFieldIf(file, save.Liveness && track.Liveness.HasValue, LivenessTag, FormatAudioFeature(track.Liveness ?? 0));
    }

    private void ApplyAtlMp4IdentityMetadata(AtlTrack file, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        SetAtlAdditionalFieldIf(file, save.Barcode, BarcodeUpperTag, track.Album?.Barcode);
        SetAtlAdditionalFieldIf(file, save.ReleaseType, ReleaseTypeRawTag, ResolveReleaseType(track));
        var releaseDate = ResolveReleaseDate(track);
        SetAtlAdditionalFieldIf(file, save.ReleaseDate && CustomDate.FromString(releaseDate ?? string.Empty).IsValid(), "DATE", releaseDate);
        SetAtlAdditionalFieldIf(file, save.PublishDate, OriginalDateUpperTag, ResolvePublishDate(track));
        SetAtlAdditionalFieldIf(file, save.CatalogNumber, CatalogNumberUpperTag, track.CatalogNumber);
        SetAtlAdditionalFieldIf(file, save.Version, "desc", track.TitleVersion);
        SetAtlAdditionalFieldIf(file, save.Mood, "MOOD", track.Mood);
        SetAtlAdditionalFieldIf(file, save.Activity, "ACTIVITY", track.Activity);
        SetAtlAdditionalFieldIf(file, save.Language, LanguageRawTag, track.Language);
        SetAtlAdditionalFieldIf(file, save.Style, StyleUpperTag, SanitizeStyles(track.Styles));
        SetAtlAdditionalFieldIf(file, save.Remixer, RemixerUpperTag, track.Remixers);
        WriteAtlOtherTags(file, track, save);
        SetAtlAdditionalFieldIf(file, save.MetaTags, TaggedDateTag, BuildTaggedDate());
        SetAtlAdditionalFieldIf(file, save.Explicit, ItunesAdvisoryTag, track.Explicit ? "1" : "0");
        SetAtlAdditionalFieldIf(file, save.ReplayGain, ReplayGainRawTag, track.ReplayGain);

        if (save.Label)
        {
            file.Publisher = track.Album?.Label ?? string.Empty;
            SetAtlAdditionalFieldIf(file, true, PublisherUpperTag, track.Album?.Label);
        }

        if (save.Isrc && !string.IsNullOrWhiteSpace(track.ISRC))
        {
            file.ISRC = track.ISRC;
            SetAtlAdditionalField(file, "ISRC", track.ISRC);
        }

        if (TryGetAppleDigitalMasterMarker(track, out var appleDigitalMasterMarker))
        {
            SetAtlAdditionalField(file, AppleDigitalMasterTag, appleDigitalMasterMarker);
        }
    }

    private static void ApplyAtlMp4ContributorMetadata(AtlTrack file, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        if (track.Contributors.Count == 0)
        {
            return;
        }

        foreach (var contributor in track.Contributors)
        {
            var role = contributor.Key.ToUpperInvariant();
            if (SupportedContributorRoles.Contains(role)
                && ShouldWriteContributorRole(save, role)
                && contributor.Value is List<string> people)
            {
                SetAtlAdditionalField(file, role, people);
                continue;
            }

            if (role == "MUSICPUBLISHER"
                && save.InvolvedPeople
                && contributor.Value is List<string> publishers)
            {
                SetAtlAdditionalField(file, "ORGANIZATION", publishers);
            }
        }
    }

    private static void ApplyAtlMp4OwnershipAndCompilationMetadata(AtlTrack file, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        if (save.Copyright)
        {
            file.Copyright = track.Copyright ?? string.Empty;
            SetAtlAdditionalFieldIf(file, true, "COPYRIGHT", track.Copyright);
        }

        if ((save.SavePlaylistAsCompilation && track.Playlist != null) || track.Album?.RecordType == CompilationRecordType)
        {
            SetAtlAdditionalField(file, "COMPILATION", CompilationEnabledValue);
        }
    }

    private static void ApplyAtlMp4SourceMetadata(AtlTrack file, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        var sourceId = ResolveSourceId(track);
        if (save.Source)
        {
            SetAtlAdditionalField(file, SourceUpperTag, ResolveSourceName(track));
            if (!string.IsNullOrWhiteSpace(sourceId))
            {
                SetAtlAdditionalField(file, SourceIdUpperTag, sourceId);
            }
        }

        SetAtlAdditionalFieldIf(file, save.Url, WwwAudioFileTag, ResolveTrackUrl(track));

        if (save.TrackId)
        {
            if (!string.IsNullOrWhiteSpace(sourceId))
            {
                SetAtlAdditionalField(file, $"{ResolveSourceTagPrefix(track)}_TRACK_ID", sourceId);
            }

            SetAtlAdditionalFieldIf(file, true, SpotifyTrackIdTag, ResolveSpotifyTrackId(track));
            SetAtlAdditionalFieldIf(file, true, DeezerTrackIdTag, ResolveDeezerTrackId(track));
            SetAtlAdditionalFieldIf(file, true, AppleTrackIdTag, ResolveAppleTrackId(track));
        }

        if (save.ReleaseId)
        {
            var releaseId = ResolveReleaseId(track);
            if (!string.IsNullOrWhiteSpace(releaseId))
            {
                SetAtlAdditionalField(file, $"{ResolveSourceTagPrefix(track)}_RELEASE_ID", releaseId);
            }
        }

        SetAtlAdditionalFieldIf(file, save.RecordingId, RecordingIdUpperTag, ResolveRecordingId(track));
        SetAtlAdditionalFieldIf(file, save.ArtistId, ArtistIdUpperTag, ResolveArtistId(track));
        SetAtlAdditionalFieldIf(file, save.AlbumArtistId, AlbumArtistIdUpperTag, ResolveAlbumArtistId(track));
        SetAtlAdditionalFieldIf(file, save.ReleaseGroupId, ReleaseGroupIdUpperTag, ResolveReleaseGroupId());
        SetAtlAdditionalFieldIf(file, save.AlbumId, AlbumIdUpperTag, ResolveAlbumId(track));
        SetAtlAdditionalFieldIf(file, save.ReleaseStatus, ReleaseStatusUpperTag, ResolveReleaseStatus());
        SetAtlAdditionalFieldIf(file, save.ReleaseCountry, ReleaseCountryUpperTag, ResolveReleaseCountry());
        SetAtlAdditionalFieldIf(file, save.Media, MediaUpperTag, ResolveMedia());
    }

    private static void ApplyAtlMp4RatingMetadata(AtlTrack file, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        if (!save.Rating || track.Rank <= 0)
        {
            return;
        }

        var rank = Math.Round(track.Rank / 10000.0);
        SetAtlAdditionalField(file, RatingUpperTag, rank.ToString(CultureInfo.InvariantCulture));
    }

    private void ApplyAtlMp4CompatibilityAliases(AtlTrack file, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        ApplyAtlMp4PrimaryCompatibilityAliases(file, track, save);
        ApplyAtlMp4DateAndSequenceCompatibilityAliases(file, track, save);
        ApplyAtlMp4AdditionalCompatibilityAliases(file, track, save);
    }

    private void ApplyAtlMp4PrimaryCompatibilityAliases(AtlTrack file, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        ApplyAtlTitleAndArtistCompatibilityAliases(file, track, save);
        ApplyAtlAlbumCompatibilityAliases(file, track, save);
    }

    private static void ApplyAtlTitleAndArtistCompatibilityAliases(AtlTrack file, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        if (save.Title)
        {
            var title = string.IsNullOrWhiteSpace(file.Title) ? track.Title : file.Title;
            SetAtlAdditionalField(file, "TITLE", title);
            SetAtlAdditionalField(file, "TIT2", title);
        }

        if (save.Artist && (track.Artists.Count > 0 || !string.IsNullOrWhiteSpace(track.MainArtist?.Name)))
        {
            var artistValue = string.IsNullOrWhiteSpace(file.Artist)
                ? ResolveAtlArtistValue(track, save)
                : file.Artist;
            SetAtlAdditionalField(file, "ARTIST", artistValue);
            SetAtlAdditionalField(file, "TPE1", artistValue);
        }

        if (save.AlbumArtist)
        {
            var albumArtist = string.IsNullOrWhiteSpace(file.AlbumArtist)
                ? ResolvePrimaryAlbumArtist(track)
                : file.AlbumArtist;
            SetAtlAdditionalField(file, "ALBUMARTIST", albumArtist);
            SetAtlAdditionalField(file, "TPE2", albumArtist);
        }
    }

    private void ApplyAtlAlbumCompatibilityAliases(AtlTrack file, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        if (save.Album)
        {
            var album = string.IsNullOrWhiteSpace(file.Album) ? track.Album?.Title : file.Album;
            SetAtlAdditionalField(file, "ALBUM", album);
            SetAtlAdditionalField(file, "TALB", album);
        }

        if (save.Genre && track.Album?.Genre is { Count: > 0 })
        {
            var genreValue = string.IsNullOrWhiteSpace(file.Genre)
                ? string.Join(", ", SanitizeGenres(track.Album.Genre))
                : file.Genre;
            SetAtlAdditionalField(file, "GENRE", genreValue);
            SetAtlAdditionalField(file, "TCON", genreValue);
        }
    }

    private static void ApplyAtlMp4DateAndSequenceCompatibilityAliases(AtlTrack file, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        ApplyAtlDateCompatibilityAliases(file, track, save);
        ApplyAtlSequenceCompatibilityAliases(file, track, save);
    }

    private static void ApplyAtlDateCompatibilityAliases(AtlTrack file, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        if (save.Date && track.Date != null)
        {
            if (track.Date.IsValid())
            {
                SetAtlAdditionalField(file, "DATE", track.DateString);
                SetAtlAdditionalField(file, "TDRC", track.DateString);
            }

            if (track.Date.IsValid())
                SetAtlAdditionalField(file, "TDAT", $"{track.Date.Day}{track.Date.Month}");
        }
        else if (save.Year && TryResolveMp4Year(track.Date, out var year))
        {
            SetAtlAdditionalField(file, "TDRC", year.ToString(CultureInfo.InvariantCulture));
        }
    }

    private static void ApplyAtlSequenceCompatibilityAliases(AtlTrack file, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        if (save.TrackNumber && track.TrackNumber > 0)
        {
            SetAtlAdditionalField(file, "TRACKNUMBER", track.TrackNumber.ToString(CultureInfo.InvariantCulture));
            SetAtlAdditionalField(file, "TRCK", FormatTrackOrDiscSequence(track.TrackNumber, save.TrackTotal ? track.Album?.TrackTotal : null));
        }

        if (save.TrackTotal && track.Album?.TrackTotal > 0)
        {
            SetAtlAdditionalField(file, "TRACKTOTAL", track.Album.TrackTotal.ToString(CultureInfo.InvariantCulture));
        }

        if (save.DiscNumber && track.DiscNumber > 0)
        {
            SetAtlAdditionalField(file, "DISCNUMBER", track.DiscNumber.ToString(CultureInfo.InvariantCulture));
            SetAtlAdditionalField(file, "TPOS", FormatTrackOrDiscSequence(track.DiscNumber, save.DiscTotal ? track.Album?.DiscTotal : null));
        }

        if (save.DiscTotal && track.Album?.DiscTotal is > 0)
        {
            SetAtlAdditionalField(file, "DISCTOTAL", track.Album.DiscTotal.Value.ToString(CultureInfo.InvariantCulture));
        }
    }

    private static void ApplyAtlMp4AdditionalCompatibilityAliases(AtlTrack file, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        if (save.Length)
        {
            SetAtlAdditionalField(file, "TLEN", (track.Duration * 1000).ToString(CultureInfo.InvariantCulture));
        }

        if (save.Bpm && track.Bpm > 0)
        {
            SetAtlAdditionalField(file, "BPM", track.Bpm.ToString(CultureInfo.InvariantCulture));
            SetAtlAdditionalField(file, "TBPM", track.Bpm.ToString(CultureInfo.InvariantCulture));
        }

        if (save.Label)
        {
            SetAtlAdditionalField(file, "LABEL", track.Album?.Label);
            SetAtlAdditionalField(file, "TPUB", track.Album?.Label);
        }

        if (save.Isrc)
        {
            SetAtlAdditionalField(file, "TSRC", track.ISRC);
        }

        SetAtlAdditionalFieldIf(file, save.Key, "INITIALKEY", track.Key);
    }

    private static void ApplyCommonAlbumArtistAndSequenceTags(Tag tag, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        if (save.AlbumArtist)
        {
            tag.AlbumArtists = new[] { ResolvePrimaryAlbumArtist(track) };
        }

        if (save.TrackNumber && track.TrackNumber > 0)
        {
            tag.Track = (uint)track.TrackNumber;
        }

        if (save.TrackTotal && track.Album?.TrackTotal > 0)
        {
            tag.TrackCount = (uint)track.Album.TrackTotal;
        }

        if (save.DiscNumber && track.DiscNumber > 0)
        {
            tag.Disc = (uint)track.DiscNumber;
        }

        if (save.DiscTotal)
        {
            var discTotal = track.Album?.DiscTotal;
            if (discTotal is > 0)
            {
                tag.DiscCount = (uint)discTotal.Value;
            }
        }
    }

    private static void ApplyAtlAlbumArtistAndSequenceTags(AtlTrack file, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        if (save.AlbumArtist)
        {
            file.AlbumArtist = ResolvePrimaryAlbumArtist(track);
        }

        if (save.TrackNumber && track.TrackNumber > 0)
        {
            file.TrackNumber = track.TrackNumber;
        }

        if (save.TrackTotal && track.Album?.TrackTotal > 0)
        {
            file.TrackTotal = track.Album.TrackTotal;
        }

        if (save.DiscNumber && track.DiscNumber > 0)
        {
            file.DiscNumber = track.DiscNumber;
        }

        if (save.DiscTotal)
        {
            var discTotal = track.Album?.DiscTotal;
            if (discTotal is > 0)
            {
                file.DiscTotal = discTotal.Value;
            }
        }
    }

    private static string ResolveAtlArtistValue(DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        if (save.MultiArtistSeparator == DefaultMultiArtistSeparator)
        {
            return track.Artists.Count > 0
                ? string.Join(", ", track.Artists.Where(static value => !string.IsNullOrWhiteSpace(value)))
                : track.MainArtist?.Name ?? UnknownValue;
        }

        return ResolveMultiArtistValue(track, save);
    }

    private static string FormatTrackOrDiscSequence(int number, int? total)
    {
        if (total is > 0)
        {
            return $"{number:D2}/{total.Value.ToString(CultureInfo.InvariantCulture)}";
        }

        return number.ToString(CultureInfo.InvariantCulture);
    }

    private static void ApplyAtlLyricsMetadata(AtlTrack file, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        var lyrics = new List<AtlLyricsInfo>();
        if (save.Lyrics && !string.IsNullOrWhiteSpace(track.Lyrics?.Unsync))
        {
            lyrics.Add(new AtlLyricsInfo
            {
                ContentType = AtlLyricsInfo.LyricsType.LYRICS,
                Format = AtlLyricsInfo.LyricsFormat.UNSYNCHRONIZED,
                LanguageCode = "eng",
                UnsynchronizedLyrics = track.Lyrics.Unsync
            });
            SetAtlAdditionalField(file, LyricsUpperTag, track.Lyrics.Unsync);
        }

        if (save.SyncedLyrics && TryGetSyncedLyricsText(track.Lyrics, out var syncedLyricsText))
        {
            lyrics.Add(new AtlLyricsInfo
            {
                ContentType = AtlLyricsInfo.LyricsType.LYRICS,
                Format = AtlLyricsInfo.LyricsFormat.LRC,
                LanguageCode = "eng",
                UnsynchronizedLyrics = syncedLyricsText
            });
            SetAtlAdditionalField(file, LyricsSyncedTag, syncedLyricsText);
        }

        if (lyrics.Count > 0)
        {
            file.Lyrics = lyrics;
        }
    }

    private static void SetAtlAdditionalFieldIf(AtlTrack file, bool condition, string field, string? value)
    {
        if (condition && !string.IsNullOrWhiteSpace(value))
        {
            SetAtlAdditionalField(file, field, value);
        }
    }

    private static void SetAtlAdditionalFieldIf(AtlTrack file, bool condition, string field, IReadOnlyCollection<string>? values)
    {
        if (condition && values is { Count: > 0 })
        {
            SetAtlAdditionalField(file, field, values);
        }
    }

    private void WriteAtlOtherTags(AtlTrack file, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        if (!save.OtherTags || track.OtherTags.Count == 0)
        {
            return;
        }

        foreach (var pair in track.OtherTags)
        {
            SetAtlAdditionalField(file, pair.Key, NormalizeOtherTagValues(pair.Key, pair.Value));
        }
    }

    private static void SetAtlAdditionalField(AtlTrack file, string field, IEnumerable<string> values)
    {
        SetAtlAdditionalField(file, field, string.Join("; ", values.Where(static value => !string.IsNullOrWhiteSpace(value))));
    }

    private static void SetAtlAdditionalField(AtlTrack file, string field, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        file.AdditionalFields[field] = value;
    }

    private static void ApplyFlacOrMp4PerformerTags(
        Tag tag,
        DeezSpoTag.Core.Models.Track track,
        TagSettings save,
        Action<string[]> writeArtistsTag)
    {
        if (!save.Artist || track.Artists.Count == 0)
        {
            return;
        }

        if (save.MultiArtistSeparator == DefaultMultiArtistSeparator)
        {
            tag.Performers = track.Artists.ToArray();
            return;
        }

        tag.Performers = save.MultiArtistSeparator == NothingSeparator
            ? new[] { track.MainArtist?.Name ?? UnknownValue }
            : new[] { track.ArtistsString };

        if (save.Artists)
        {
            writeArtistsTag(new[] { ResolveMultiArtistValue(track, save) });
        }
    }

    private void SetVorbisCommentIf(Tag tag, bool condition, string field, string? value)
    {
        if (condition && !string.IsNullOrWhiteSpace(value))
        {
            SetVorbisComment(tag, field, new[] { value });
        }
    }

    private void SetVorbisCommentListIf(Tag tag, bool condition, string field, IReadOnlyCollection<string>? values)
    {
        if (condition && values is { Count: > 0 })
        {
            SetVorbisComment(tag, field, values);
        }
    }

    private void WriteVorbisOtherTags(Tag tag, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        if (!save.OtherTags || track.OtherTags.Count == 0)
        {
            return;
        }

        foreach (var pair in track.OtherTags)
        {
            SetVorbisComment(tag, pair.Key, NormalizeOtherTagValues(pair.Key, pair.Value));
        }
    }

    private static bool ShouldWriteContributorRole(TagSettings save, string role)
    {
        return role == "COMPOSER"
            ? save.Composer
            : save.InvolvedPeople;
    }

    private bool VerifyMp4TagPersistence(string path, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        var validators = BuildMp4PersistenceValidators(track, save);
        if (validators.Count == 0)
        {
            return true;
        }

        try
        {
            var file = new AtlTrack(path);
            return validators.All(validator => validator(file));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
            _logger.LogDebug(ex, "MP4 tag verification failed for {Path}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(path));            }
            return false;
        }
    }

    private static List<Func<AtlTrack, bool>> BuildMp4PersistenceValidators(DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        var validators = new List<Func<AtlTrack, bool>>();

        if (save.Title && !string.IsNullOrWhiteSpace(track.Title))
        {
            validators.Add(tag => MetadataValueEquals(tag.Title, track.Title));
        }

        if (save.Artist && (track.Artists.Count > 0 || !string.IsNullOrWhiteSpace(track.MainArtist?.Name)))
        {
            var expectedArtist = ResolveAtlArtistValue(track, save);
            validators.Add(tag => MetadataValueEquals(tag.Artist, expectedArtist));
        }

        if (save.Album && !string.IsNullOrWhiteSpace(track.Album?.Title))
        {
            var expectedAlbum = track.Album.Title;
            validators.Add(tag => MetadataValueEquals(tag.Album, expectedAlbum));
        }

        if (save.TrackNumber && track.TrackNumber > 0)
            validators.Add(tag => tag.TrackNumber == track.TrackNumber);
        if (save.TrackTotal && track.Album?.TrackTotal > 0)
            validators.Add(tag => tag.TrackTotal == track.Album.TrackTotal);
        if (save.DiscNumber && track.DiscNumber > 0)
            validators.Add(tag => tag.DiscNumber == track.DiscNumber);
        if (save.DiscTotal && track.Album?.DiscTotal is > 0)
            validators.Add(tag => tag.DiscTotal == track.Album.DiscTotal);

        if (save.Year && TryResolveMp4Year(track.Date, out var year))
        {
            validators.Add(tag => tag.Year == year);
        }

        if (save.Date && track.Date != null && track.Date.IsValid())
        {
            var dateYear = int.Parse(track.Date.Year, CultureInfo.InvariantCulture);
            validators.Add(tag => tag.Year == dateYear);
        }

        if (save.Isrc && !string.IsNullOrWhiteSpace(track.ISRC))
        {
            validators.Add(static tag => !string.IsNullOrWhiteSpace(tag.ISRC));
        }

        var expectsCover = save.Cover
            && !string.IsNullOrWhiteSpace(track.Album?.EmbeddedCoverPath)
            && System.IO.File.Exists(track.Album.EmbeddedCoverPath);
        if (expectsCover)
        {
            validators.Add(static tag => tag.EmbeddedPictures?.Count > 0);
        }

        return validators;
    }

    private static bool TryResolveMp4Year(CustomDate? date, out int year)
        => int.TryParse(date?.Year, NumberStyles.None, CultureInfo.InvariantCulture, out year)
            && year is >= 1000 and <= 9999;

    private static bool MetadataValueEquals(string? actual, string? expected)
    {
        return string.Equals(
            actual?.Trim(),
            expected?.Trim(),
            StringComparison.OrdinalIgnoreCase);
    }

    #endregion

    #region Helper Methods
    private static string ResolveSourceName(DeezSpoTag.Core.Models.Track track)
    {
        var source = string.IsNullOrWhiteSpace(track.Source) ? DeezerSource : track.Source.Trim();
        return source;
    }

    private static string ResolveSourceId(DeezSpoTag.Core.Models.Track track)
    {
        if (!string.IsNullOrWhiteSpace(track.SourceId))
        {
            return track.SourceId.Trim();
        }

        var source = ResolveSourceName(track).Trim().ToLowerInvariant();
        if (source == DeezerSource && !string.IsNullOrWhiteSpace(track.Id) && track.Id.All(char.IsDigit))
        {
            return track.Id.Trim();
        }

        return string.Empty;
    }

    private static string ResolveSourceTagPrefix(DeezSpoTag.Core.Models.Track track)
    {
        return ResolveSourceName(track).ToUpperInvariant();
    }

    private static string? ResolveReleaseId(DeezSpoTag.Core.Models.Track track)
    {
        if (!string.IsNullOrWhiteSpace(track.Album?.Id))
        {
            return track.Album.Id;
        }

        return null;
    }

    private static string? ResolveRecordingId(DeezSpoTag.Core.Models.Track track)
        => NullIfEmpty(ResolveSourceId(track));

    private static string? ResolveAlbumId(DeezSpoTag.Core.Models.Track track)
        => ResolveReleaseId(track);

    private static string? ResolveArtistId(DeezSpoTag.Core.Models.Track track)
        => NormalizeEntityId(track.MainArtist?.Id);

    private static string? ResolveAlbumArtistId(DeezSpoTag.Core.Models.Track track)
        => NormalizeEntityId(track.Album?.MainArtist?.Id);

    private static string? ResolveReleaseGroupId()
        => null;

    private static string? ResolveReleaseStatus()
        => null;

    private static string? ResolveReleaseCountry()
        => null;

    private static string? ResolveMedia()
        => null;

    private static string? NormalizeEntityId(string? value)
    {
        var normalized = NullIfEmpty(value);
        return normalized is null || normalized == "0" ? null : normalized;
    }

    private static string? NullIfEmpty(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? ResolveTrackUrl(DeezSpoTag.Core.Models.Track track)
    {
        if (!string.IsNullOrWhiteSpace(track.DownloadURL))
        {
            return track.DownloadURL;
        }

        var sourceId = ResolveSourceId(track);
        if (string.IsNullOrWhiteSpace(sourceId))
        {
            return null;
        }

        var source = ResolveSourceName(track).Trim().ToLowerInvariant();
        return source switch
        {
            SpotifySource => $"https://open.spotify.com/track/{sourceId}",
            DeezerSource => $"https://www.deezer.com/track/{sourceId}",
            _ => null
        };
    }

    private static string? ResolveReleaseType(DeezSpoTag.Core.Models.Track track)
    {
        return FirstNonEmpty(track.ReleaseType, track.Album?.RecordType);
    }

    private static readonly string[] AlbumDateSeedExtensions =
        [".flac", ".mp3", ".m4a", ".mp4", ".aac", ".alac", ".ogg", ".opus", ".wav"];

    private static void ApplyAlbumDateConsensus(string writePath, DeezSpoTag.Core.Models.Track track)
    {
        if (track.Playlist != null || track.Album == null || string.IsNullOrWhiteSpace(track.Album.Title))
        {
            return;
        }

        var sibling = TryReadSiblingAlbumDate(writePath, track.Album.Title);
        if (string.IsNullOrWhiteSpace(sibling))
        {
            return;
        }

        track.Album.DateString = sibling;
    }

    private static string? TryReadSiblingAlbumDate(string writePath, string albumTitle)
    {
        IEnumerable<string> siblings;
        try
        {
            var directory = Path.GetDirectoryName(writePath);
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            {
                return null;
            }

            siblings = Directory.EnumerateFiles(directory).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }

        foreach (var sibling in siblings)
        {
            if (string.Equals(sibling, writePath, StringComparison.OrdinalIgnoreCase)
                || !AlbumDateSeedExtensions.Contains(Path.GetExtension(sibling), StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                using var file = TagLib.File.Create(sibling);
                if (!string.Equals(file.Tag.Album?.Trim(), albumTitle.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var date = ReadSiblingDateString(file);
                if (!string.IsNullOrWhiteSpace(date))
                {
                    return date;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                continue;
            }
        }

        return null;
    }

    private static string? ReadSiblingDateString(TagLib.File file)
    {
        if (file.GetTag(TagTypes.Xiph, false) is TagLib.Ogg.XiphComment xiph)
        {
            var value = xiph.GetField("DATE").FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        if (file.GetTag(TagTypes.Id3v2, false) is TagLib.Id3v2.Tag id3)
        {
            var frame = id3.GetFrames<TagLib.Id3v2.TextInformationFrame>()
                .FirstOrDefault(candidate => candidate.FrameId.ToString() == "TDRC");
            var value = frame?.Text.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return file.Tag.Year > 0
            ? file.Tag.Year.ToString(CultureInfo.InvariantCulture)
            : null;
    }

    private static string? ResolveReleaseDate(DeezSpoTag.Core.Models.Track track)
    {
        if (track.Playlist == null && !string.IsNullOrWhiteSpace(track.Album?.Title))
        {
            var albumDate = FirstNonEmpty(track.Album.DateString, FormatIsoDate(track.Album.ReleaseDate));
            if (!string.IsNullOrWhiteSpace(albumDate))
            {
                return albumDate;
            }
        }

        return FirstNonEmpty(track.DateString, FormatIsoDate(track.Album?.ReleaseDate));
    }

    private static string? ResolvePublishDate(DeezSpoTag.Core.Models.Track track)
    {
        return FirstNonEmpty(track.PublishDate, track.PhysicalReleaseDate);
    }

    private static string? FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value))?.Trim();

    private static string? FormatIsoDate(DateTime? value)
    {
        return value?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private static string BuildTaggedDate()
    {
        return $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}_DL";
    }

    private static string FormatAudioFeature(double value)
    {
        return value.ToString("0.###", CultureInfo.InvariantCulture);
    }

    private void SetCustomFrameIfPresent(
        Tag tag,
        string frameId,
        string description,
        string? value,
        TagSettings save)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        SetCustomFrame(tag, frameId, description, value, save);
    }

    private static string? ResolveSpotifyTrackId(DeezSpoTag.Core.Models.Track track)
    {
        return TrackIdNormalization.TryResolveSpotifyTrackId(track, out var spotifyTrackId)
            ? spotifyTrackId
            : null;
    }

    private static string? ResolveDeezerTrackId(DeezSpoTag.Core.Models.Track track)
    {
        return ResolveTrackIdFromUrls(
            track,
            directKey: "deezer_track_id",
            fallbackUrlKey: DeezerSource,
            marker: "/track/");
    }

    private static string? ResolveAppleTrackId(DeezSpoTag.Core.Models.Track track)
    {
        return ResolveTrackIdFromUrls(
            track,
            directKey: "apple_track_id",
            fallbackUrlKey: AppleSource,
            marker: "?i=");
    }

    private static string? ResolveTrackIdFromUrls(
        DeezSpoTag.Core.Models.Track track,
        string directKey,
        string fallbackUrlKey,
        string marker)
    {
        if (track.Urls.TryGetValue(directKey, out var direct) && !string.IsNullOrWhiteSpace(direct))
        {
            return direct.Trim();
        }

        if (!track.Urls.TryGetValue(fallbackUrlKey, out var url) || string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        return ParseTrackIdFromUrl(url, marker);
    }

    private static string? ParseTrackIdFromUrl(string url, string marker)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var index = url.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return null;
        }

        var start = index + marker.Length;
        if (start >= url.Length)
        {
            return null;
        }

        var end = url.IndexOfAny(['&', '?', '/', '#'], start);
        var id = end >= 0 ? url[start..end] : url[start..];
        var trimmed = id.Trim();
        return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
    }

    private static async Task AttachCoverArtAsync(TagLib.Tag tag, string? embeddedCoverPath, TagSettings save)
    {
        if (string.IsNullOrEmpty(embeddedCoverPath) || !System.IO.File.Exists(embeddedCoverPath))
        {
            return;
        }

        var coverData = await System.IO.File.ReadAllBytesAsync(embeddedCoverPath);
        if (coverData.Length == 0)
        {
            return;
        }

        if (tag is TagLib.Id3v2.Tag id3Tag)
        {
            SetId3CoverFrame(id3Tag, coverData, save.CoverDescriptionUTF8, embeddedCoverPath);
            return;
        }

        var mimeType = CoverArtMimeTypeResolver.Resolve(embeddedCoverPath, coverData);
        tag.Pictures = new[]
        {
            new TagLib.Picture(coverData)
            {
                Type = PictureType.FrontCover,
                Description = CoverDescription,
                MimeType = mimeType
            }
        };
    }

    private static async Task AttachAtlCoverArtAsync(AtlTrack file, string? embeddedCoverPath)
    {
        if (string.IsNullOrEmpty(embeddedCoverPath) || !System.IO.File.Exists(embeddedCoverPath))
        {
            return;
        }

        var coverData = await System.IO.File.ReadAllBytesAsync(embeddedCoverPath);
        if (coverData.Length == 0)
        {
            return;
        }

        file.EmbeddedPictures.Clear();
        var picture = AtlPictureInfo.fromBinaryData(
            coverData,
            AtlPictureInfo.PIC_TYPE.Front,
            AtlTagType.NATIVE,
            null,
            0);
        picture.Description = CoverDescription;
        file.EmbeddedPictures.Add(picture);
    }

    /// <summary>
    /// Set custom ID3v2 frame
    /// </summary>
    private void SetCustomFrame(Tag tag, string frameId, string description, string value, TagSettings save)
    {
        try
        {
            if (tag is TagLib.Id3v2.Tag id3Tag)
            {
                if (frameId == "TXXX")
                {
                    var frame = TagLib.Id3v2.UserTextInformationFrame.Get(id3Tag, description ?? string.Empty, true);
                    if (save.UseNullSeparator)
                    {
                        frame.TextEncoding = TagLib.StringType.UTF16;
                    }
                    frame.Text = BuildId3TextValues(value, save.UseNullSeparator);
                }
                else
                {
                    var frame = TagLib.Id3v2.TextInformationFrame.Get(id3Tag, frameId, true);
                    if (save.UseNullSeparator)
                    {
                        frame.TextEncoding = TagLib.StringType.UTF16;
                    }
                    frame.Text = BuildId3TextValues(value, save.UseNullSeparator);
                }
            }
            else
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug("Skipping custom frame {FrameId}; ID3v2 tag not available", DeezSpoTag.Core.Security.LogSanitizer.OneLine(frameId));                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to set custom frame {FrameId}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(frameId));
        }
    }

    private static void SetId3CoverFrame(TagLib.Id3v2.Tag id3Tag, byte[] coverData, bool coverDescriptionUtf8, string? embeddedCoverPath = null)
    {
        var mimeType = CoverArtMimeTypeResolver.Resolve(embeddedCoverPath, coverData);
        var picture = new TagLib.Picture(coverData)
        {
            Type = PictureType.FrontCover,
            Description = CoverDescription,
            MimeType = mimeType
        };
        id3Tag.RemoveFrames("APIC");
        var apic = new TagLib.Id3v2.AttachmentFrame(picture)
        {
            TextEncoding = coverDescriptionUtf8 ? TagLib.StringType.UTF8 : TagLib.StringType.Latin1
        };
        id3Tag.AddFrame(apic);
    }

    private static string[] BuildId3TextValues(string value, bool useNullSeparator)
    {
        if (!useNullSeparator)
        {
            return new[] { value };
        }

        var split = value
            .Split('\0', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return split.Length > 0 ? split : new[] { value };
    }

    /// <summary>
    /// Set lyrics frame
    /// </summary>
    private void SetLyricsFrame(Tag tag, string lyrics)
    {
        try
        {
            if (tag is TagLib.Id3v2.Tag id3Tag)
            {
                var frame = TagLib.Id3v2.UnsynchronisedLyricsFrame.Get(id3Tag, "eng", string.Empty, true);
                frame.Text = lyrics;
            }
            else
            {
                _logger.LogDebug("Skipping lyrics frame; ID3v2 tag not available");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to set lyrics frame");
        }
    }

    /// <summary>
    /// Set synchronized lyrics frame (SYLT) for ID3v2 tags.
    /// </summary>
    private void SetSyncedLyricsFrame(Tag tag, DeezSpoTag.Core.Models.Lyrics lyrics)
    {
        try
        {
            if (tag is not TagLib.Id3v2.Tag id3Tag)
            {
                _logger.LogDebug("Skipping synced lyrics frame; ID3v2 tag not available");
                return;
            }

            var syncedText = BuildSynchedTextEntries(lyrics);
            if (syncedText.Count == 0)
            {
                return;
            }

            var frame = new TagLib.Id3v2.SynchronisedLyricsFrame(string.Empty, "eng", TagLib.Id3v2.SynchedTextType.Lyrics)
            {
                Format = TagLib.Id3v2.TimestampFormat.AbsoluteMilliseconds,
                Text = syncedText.ToArray()
            };
            id3Tag.AddFrame(frame);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to set synchronized lyrics frame");
        }
    }

    /// <summary>
    /// Set Vorbis comment for FLAC files
    /// </summary>
    private void SetVorbisComment(Tag tag, string field, IEnumerable<string> values)
    {
        try
        {
            if (tag is TagLib.Ogg.XiphComment xiph)
            {
                xiph.SetField(field, values.ToArray());
            }
            else
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug("Skipping Vorbis comment {Field}; Xiph tag not available", DeezSpoTag.Core.Security.LogSanitizer.OneLine(field));                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to set Vorbis comment {Field}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(field));
        }
    }

    private static bool TryGetAppleDigitalMasterMarker(DeezSpoTag.Core.Models.Track track, out string marker)
    {
        marker = string.Empty;
        if (track?.Urls == null)
        {
            return false;
        }

        if (!track.Urls.TryGetValue("apple_digital_master", out var value)
            && !track.Urls.TryGetValue(AppleDigitalMasterTag, out value))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        marker = value.Trim();
        return true;
    }

    private static string ResolveMultiArtistValue(DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        if (save.MultiArtistSeparator == NothingSeparator)
        {
            return track.MainArtist?.Name ?? UnknownValue;
        }

        if (save.MultiArtistSeparator == DefaultMultiArtistSeparator)
        {
            return string.Join(", ", track.Artists);
        }

        return track.ArtistsString;
    }

    private static bool TryGetSyncedLyricsText(DeezSpoTag.Core.Models.Lyrics? lyrics, out string syncedText)
    {
        syncedText = string.Empty;
        if (lyrics == null)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(lyrics.Sync))
        {
            syncedText = lyrics.Sync;
            return true;
        }

        if (lyrics.SyncID3 == null || lyrics.SyncID3.Count == 0)
        {
            return false;
        }

        var lines = new List<string>();
        foreach (var line in lyrics.SyncID3)
        {
            if (line == null || line.Timestamp < 0)
            {
                continue;
            }

            var minutes = line.Timestamp / 60000;
            var seconds = (line.Timestamp % 60000) / 1000;
            var centiseconds = (line.Timestamp % 1000) / 10;
            lines.Add($"[{minutes:D2}:{seconds:D2}.{centiseconds:D2}]{line.Text ?? string.Empty}");
        }

        if (lines.Count == 0)
        {
            return false;
        }

        syncedText = string.Join('\n', lines);
        return true;
    }

    private static List<TagLib.Id3v2.SynchedText> BuildSynchedTextEntries(DeezSpoTag.Core.Models.Lyrics lyrics)
    {
        var entries = new List<TagLib.Id3v2.SynchedText>();
        if (TryAddSynchedTextFromSyncId3(lyrics, entries))
        {
            return entries;
        }

        if (string.IsNullOrWhiteSpace(lyrics.Sync))
        {
            return entries;
        }

        AddSynchedTextFromLrc(lyrics.Sync, entries);
        return entries;
    }

    private static bool TryAddSynchedTextFromSyncId3(
        DeezSpoTag.Core.Models.Lyrics lyrics,
        List<TagLib.Id3v2.SynchedText> entries)
    {
        if (lyrics.SyncID3?.Count is not > 0)
        {
            return false;
        }

        foreach (var line in lyrics.SyncID3)
        {
            if (line == null || line.Timestamp < 0)
            {
                continue;
            }

            entries.Add(new TagLib.Id3v2.SynchedText(line.Timestamp, line.Text ?? string.Empty));
        }

        return entries.Count > 0;
    }

    private static void AddSynchedTextFromLrc(string lrcText, List<TagLib.Id3v2.SynchedText> entries)
    {
        foreach (var match in lrcText
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(rawLine => LrcLineRegex.Match(rawLine))
            .Where(static match => match.Success)
            .Select(static match => match.Groups))
        {
            if (!int.TryParse(match[1].Value, out var minutes) ||
                !int.TryParse(match[2].Value, out var seconds))
            {
                continue;
            }

            var timestampMs = (minutes * 60 * 1000L) + (seconds * 1000L) + ParseLrcFractionMs(match[3].Value);
            entries.Add(new TagLib.Id3v2.SynchedText(timestampMs, match[4].Value.Trim()));
        }
    }

    private static int ParseLrcFractionMs(string fraction)
    {
        if (string.IsNullOrWhiteSpace(fraction) || !int.TryParse(fraction, out var parsedFraction))
        {
            return 0;
        }

        return fraction.Length switch
        {
            1 => parsedFraction * 100,
            2 => parsedFraction * 10,
            _ => int.Parse(fraction[..3])
        };
    }

    private async Task TagGenericAsync(string path, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        try
        {
            using var file = TagLib.File.Create(path);
            if (await TryTagWithKnownTagTypeAsync(file.TagTypesOnDisk, path, track, save))
            {
                return;
            }

            var tag = file.Tag;
            ApplyGenericFallbackTagValues(tag, track, save);
            await AttachGenericFallbackCoverAsync(tag, track, save);
            file.Save();
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Successfully tagged file via generic fallback: {Path}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(path));            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException($"Generic tagging fallback failed for {path}", ex);
        }
    }

    private async Task<bool> TryTagWithKnownTagTypeAsync(
        TagTypes tagTypesOnDisk,
        string path,
        DeezSpoTag.Core.Models.Track track,
        TagSettings save)
    {
        if ((tagTypesOnDisk & TagTypes.Id3v2) != 0)
        {
            await TagMP3Async(path, track, save);
            return true;
        }

        if ((tagTypesOnDisk & TagTypes.Xiph) != 0)
        {
            await TagFLACAsync(path, track, save);
            return true;
        }

        if ((tagTypesOnDisk & TagTypes.Apple) != 0)
        {
            await TagMP4Async(path, track, save);
            return true;
        }

        return false;
    }

    private void ApplyGenericFallbackTagValues(TagLib.Tag tag, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        ApplyGenericFallbackCoreTagValues(tag, track, save);
        ApplyGenericFallbackLyrics(tag, track, save);
    }

    private void ApplyGenericFallbackCoreTagValues(TagLib.Tag tag, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        ApplyGenericFallbackIdentityTags(tag, track, save);
        ApplyGenericFallbackSequenceTags(tag, track, save);
        ApplyGenericFallbackCatalogTags(tag, track, save);
    }

    private static void ApplyGenericFallbackIdentityTags(TagLib.Tag tag, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        if (save.Title) tag.Title = track.Title;
        if (save.Artist && track.Artists.Count > 0) tag.Performers = track.Artists.ToArray();
        if (save.Album) tag.Album = track.Album?.Title;
        if (save.AlbumArtist) tag.AlbumArtists = new[] { ResolvePrimaryAlbumArtist(track) };
    }

    private static void ApplyGenericFallbackSequenceTags(TagLib.Tag tag, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        if (save.TrackNumber && track.TrackNumber > 0) tag.Track = (uint)track.TrackNumber;
        if (save.TrackTotal && track.Album?.TrackTotal > 0) tag.TrackCount = (uint)track.Album.TrackTotal;
        if (save.DiscNumber && track.DiscNumber > 0) tag.Disc = (uint)track.DiscNumber;
        if (save.DiscTotal && track.Album?.DiscTotal is > 0) tag.DiscCount = (uint)track.Album.DiscTotal.Value;
    }

    private void ApplyGenericFallbackCatalogTags(TagLib.Tag tag, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        if (save.Genre && track.Album?.Genre is { Count: > 0 }) tag.Genres = SanitizeGenres(track.Album.Genre);
        if (save.Year && uint.TryParse(track.Date.Year, out var year)) tag.Year = year;
        if (save.Isrc && !string.IsNullOrWhiteSpace(track.ISRC)) tag.ISRC = track.ISRC;
    }

    private static void ApplyGenericFallbackLyrics(TagLib.Tag tag, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        if (save.Lyrics && !string.IsNullOrWhiteSpace(track.Lyrics?.Unsync))
        {
            tag.Lyrics = track.Lyrics.Unsync;
        }
        else if (save.SyncedLyrics && TryGetSyncedLyricsText(track.Lyrics, out var syncedText))
        {
            tag.Lyrics = syncedText;
        }
    }

    private static async Task AttachGenericFallbackCoverAsync(TagLib.Tag tag, DeezSpoTag.Core.Models.Track track, TagSettings save)
    {
        if (!save.Cover
            || string.IsNullOrEmpty(track.Album?.EmbeddedCoverPath)
            || !System.IO.File.Exists(track.Album.EmbeddedCoverPath))
        {
            return;
        }

        var coverData = await System.IO.File.ReadAllBytesAsync(track.Album.EmbeddedCoverPath);
        if (coverData.Length == 0)
        {
            return;
        }

        var mimeType = CoverArtMimeTypeResolver.Resolve(track.Album.EmbeddedCoverPath, coverData);
        if (tag is TagLib.Id3v2.Tag id3Tag)
        {
            SetId3CoverFrame(id3Tag, coverData, save.CoverDescriptionUTF8, track.Album.EmbeddedCoverPath);
            return;
        }

        var picture = new TagLib.Picture(coverData)
        {
            Type = PictureType.FrontCover,
            Description = CoverDescription,
            MimeType = mimeType
        };
        tag.Pictures = new[] { picture };
    }

    #endregion
}
