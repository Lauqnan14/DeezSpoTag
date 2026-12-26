using DeezSpoTag.Core.Models;
using DeezSpoTag.Core.Models.Qobuz;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Core.Utils;
using DeezSpoTag.Services.Metadata;
using DeezSpoTag.Services.Metadata.Qobuz;

namespace DeezSpoTag.Web.Services;

public sealed class QobuzMetadataResolver : IMetadataResolver
{
    private static readonly string[] BlockedGenres = ["other", "others"];
    // Qobuz's web player localizes genre IDs rather than displaying the API's French name.
    // Official English apiData.genre dictionary, player 8.3.0-b029:
    // https://play.qobuz.com/resources/8.3.0-b029/bundle.js
    // Only these provider identities are translated; this is not a taxonomy alias table.
    private static readonly IReadOnlyDictionary<int, string> EnglishGenreNames = new Dictionary<int, string>
    {
        [1] = "Miscellaneous",
        [2] = "Blues/Country/Folk",
        [3] = "Blues",
        [4] = "Country",
        [5] = "Folk/Americana",
        [6] = "French Music",
        [7] = "French Music interpreters",
        [8] = "Retro French Music",
        [9] = "French Rock",
        [10] = "Classical",
        [11] = "Electronic or Concrète",
        [12] = "Musique Concrète",
        [13] = "Electro",
        [14] = "Minimal Music",
        [15] = "Mélodies & Lieder",
        [16] = "Lieder (Germany)",
        [17] = "Lieder",
        [18] = "Mélodies",
        [19] = "Mélodies (England)",
        [20] = "Mélodies (Northern Europe)",
        [21] = "Mélodies (France)",
        [22] = "Concertos",
        [23] = "Other instruments",
        [24] = "Keyboard Concertos",
        [25] = "Violin Concertos",
        [26] = "Cello Concertos",
        [27] = "Chamber Music",
        [28] = "Other formations",
        [29] = "Other solo instruments",
        [30] = "Piano solo",
        [31] = "Quartets",
        [32] = "Quintets",
        [33] = "Duos",
        [34] = "Trios",
        [35] = "Violin Solos",
        [36] = "Cello Solos",
        [37] = "Symphonic Music",
        [38] = "Ballets",
        [39] = "Theatre Music",
        [40] = "Cinema Music",
        [41] = "Overtures",
        [42] = "Symphonic Poems",
        [43] = "Symphonies",
        [44] = "Vocal Music (Secular and Sacred)",
        [45] = "Cantatas (Secular)",
        [46] = "Choral Music (Choirs)",
        [47] = "Music by vocal ensembles",
        [48] = "Secular Oratorios",
        [49] = "Vocal Recitals",
        [50] = "Sacred Vocal Music",
        [51] = "Sacred Cantatas",
        [52] = "Sacred Choirs",
        [53] = "Masses, Passions, Requiems",
        [54] = "Sacred Oratorios",
        [55] = "Opera",
        [56] = "Opera Extracts",
        [57] = "Full Operas",
        [58] = "Operettas",
        [59] = "Eclectic/Other",
        [60] = "Educational",
        [61] = "Historical Documents",
        [62] = "Humour",
        [63] = "Literature",
        [64] = "Electronic",
        [65] = "Ambient",
        [66] = "Downtempo",
        [67] = "Drum & Bass",
        [68] = "House",
        [69] = "Lounge",
        [70] = "Techno",
        [71] = "Trance",
        [72] = "Trip Hop",
        [73] = "Children Ambient",
        [74] = "Accordion",
        [75] = "Stories and Nursery Rhymes",
        [76] = "Educational",
        [77] = "Karaoke",
        [78] = "Military Music",
        [79] = "Relaxation",
        [80] = "Jazz",
        [81] = "Be Bop",
        [82] = "Cool jazz",
        [83] = "Free Jazz & Avant-Garde",
        [84] = "Gospel",
        [85] = "Contemporary Jazz",
        [86] = "Jazz Fusion & Jazz Rock",
        [87] = "Gypsy Jazz",
        [88] = "Traditional Jazz & New Orleans",
        [89] = "Vocal Jazz",
        [90] = "Latin Jazz",
        [91] = "Soundtracks",
        [92] = "Film Soundtracks",
        [93] = "Musical Theatre",
        [94] = "World",
        [95] = "Africa Music",
        [96] = "Afrobeat",
        [97] = "Asia Music",
        [98] = "Brazil",
        [99] = "Celtic Music",
        [100] = "Eastern Europe Music",
        [101] = "Fado",
        [102] = "Flamenco",
        [103] = "Ethnic Music",
        [104] = "Indian Music",
        [105] = "Oriental Music",
        [106] = "Raï",
        [107] = "Salsa",
        [108] = "Tango",
        [109] = "World Music",
        [110] = "Yiddish & Klezmer",
        [111] = "Zouk & Antilles",
        [112] = "Pop/Rock",
        [113] = "Alternative & Indie",
        [114] = "Crooners",
        [115] = "Hard Rock",
        [116] = "Metal",
        [117] = "Pop",
        [118] = "Punk - New Wave",
        [119] = "Rock",
        [120] = "Progressive Rock",
        [121] = "Rockabilly",
        [122] = "International Pop",
        [123] = "Reggae",
        [124] = "Dancehall",
        [125] = "Dub",
        [126] = "Ska & Rocksteady",
        [127] = "Soul/Funk/R&B",
        [128] = "Acid Jazz",
        [129] = "Dance",
        [130] = "Disco",
        [131] = "Funk",
        [132] = "R&B",
        [133] = "Hip-Hop/Rap",
        [134] = "Soul",
        [135] = "Operettas",
        [137] = "Concertos for trumpet",
        [138] = "Concertos for Wind Instruments",
        [139] = "Crossover",
        [140] = "Documents",
        [141] = "New Age",
        [142] = "Ambient",
        [144] = "Crossover",
        [145] = "Dixieland",
        [146] = "Ragtime",
        [147] = "TV Series",
        [148] = "Video Games",
        [149] = "Latin",
        [150] = "North America Music",
        [151] = "European Music",
        [152] = "Gypsy",
        [153] = "Traditional Music",
        [154] = "Maghreb Music",
        [155] = "Russia Music",
        [156] = "Turkey Music",
        [157] = "Indie Pop",
        [158] = "Bawdy songs",
        [159] = "Christmas Music",
        [160] = "German Music",
        [161] = "Scotland Music",
        [162] = "Spain Music",
        [163] = "Greece Music",
        [164] = "Ireland Music",
        [165] = "Italian Music",
        [166] = "Portugal Music",
        [167] = "Children",
        [176] = "Secular Vocal Music",
        [173] = "Schlager",
        [171] = "Stimmungsmusik",
        [172] = "Volksmusik",
        [174] = "Irish Celtic Music",
        [175] = "Irish Pop Music",
        [168] = "Swiss Folk Music",
        [178] = "German",
        [177] = "English",
        [170] = "French",
        [179] = "Dutch",
        [180] = "Bolero",
        [181] = "Latin Urban",
        [182] = "Reggaeton",
        [183] = "MPB",
        [184] = "Bossa Nova & Brazil",
        [185] = "Samba",
        [186] = "Forro",
        [187] = "Pagode",
        [188] = "Brazilian Funk",
        [189] = "Sertanejo",
        [190] = "Japanese music",
        [191] = "J-Pop",
        [192] = "Japanese traditional",
        [193] = "Korean music",
        [194] = "K-Pop",
        [195] = "Korean traditional",
        [196] = "Anime/Video game",
        [197] = "Anime",
    };

    private readonly IQobuzMetadataService _qobuzService;
    private readonly ILogger<QobuzMetadataResolver> _logger;

    public QobuzMetadataResolver(
        IQobuzMetadataService qobuzService,
        ILogger<QobuzMetadataResolver> logger)
    {
        _qobuzService = qobuzService;
        _logger = logger;
    }

    public string SourceKey => "qobuz";

    public async Task ResolveTrackAsync(Track track, DeezSpoTagSettings settings, CancellationToken cancellationToken)
    {
        try
        {
            if (string.Equals(track.Source, SourceKey, StringComparison.OrdinalIgnoreCase)
                && int.TryParse(track.SourceId, out var knownId) && knownId > 0)
            {
                var knownTrack = await _qobuzService.GetTrack(knownId, cancellationToken);
                if (knownTrack?.Id == knownId) EnrichTrackFromQobuz(track, knownTrack);
                return;
            }

            if (!string.IsNullOrWhiteSpace(track.ISRC))
            {
                var qobuzTrack = await _qobuzService.FindTrackByISRC(track.ISRC, cancellationToken);
                if (qobuzTrack != null)
                {
                    EnrichTrackFromQobuz(track, qobuzTrack);
                    return;
                }
            }

            var albumUpc = track.Album?.UPC ?? track.Album?.Barcode;
            if (!string.IsNullOrWhiteSpace(albumUpc))
            {
                var qobuzAlbum = await _qobuzService.FindAlbumByUPC(albumUpc, cancellationToken);
                if (qobuzAlbum != null)
                {
                    var qobuzTrack = await FindTrackInAlbumAsync(qobuzAlbum, track, cancellationToken);
                    if (qobuzTrack != null)
                    {
                        EnrichTrackFromQobuz(track, qobuzTrack);
                        return;
                    }
                }
            }

            var query = $"{track.MainArtist?.Name ?? track.ArtistString} {track.Title}".Trim();
            if (string.IsNullOrWhiteSpace(query))
            {
                return;
            }

            var searchResults = await _qobuzService.SearchTracks(query, cancellationToken);
            var bestMatch = QobuzTrackMatchingService.FindBestMatch(
                track.Title,
                track.MainArtist?.Name ?? track.ArtistString,
                track.Duration > 0 ? track.Duration : null,
                searchResults);
            if (bestMatch != null)
            {
                EnrichTrackFromQobuz(track, bestMatch);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Qobuz metadata resolver failed for track {TrackId}", track.Id);
            }
        }
    }

    private async Task<QobuzTrack?> FindTrackInAlbumAsync(QobuzAlbum album, Track track, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(track.Title))
        {
            return null;
        }

        var searchQuery = $"{track.Title} {album.Title}".Trim();
        var candidates = await _qobuzService.SearchTracks(searchQuery, ct);
        if (candidates.Count == 0)
        {
            return null;
        }

        var filtered = candidates
            .Where(item => !string.IsNullOrWhiteSpace(album.Id) &&
                           string.Equals(item.Album?.Id, album.Id, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (track.TrackNumber > 0)
        {
            var byTrackNumber = filtered.FirstOrDefault(item => item.TrackNumber == track.TrackNumber);
            if (byTrackNumber != null)
            {
                return byTrackNumber;
            }
        }

        return QobuzTrackMatchingService.FindBestMatch(
            track.Title,
            track.MainArtist?.Name ?? track.ArtistString,
            track.Duration > 0 ? track.Duration : null,
            filtered.Count > 0 ? filtered : candidates);
    }

    private void EnrichTrackFromQobuz(Track track, QobuzTrack qobuzTrack)
    {
        if (qobuzTrack.TrackNumber > 0) track.TrackNumber = qobuzTrack.TrackNumber;
        if (qobuzTrack.MediaNumber > 0) track.DiscNumber = qobuzTrack.MediaNumber;
        track.QobuzId = qobuzTrack.Id.ToString();
        track.QobuzAlbumId = qobuzTrack.Album?.Id;
        track.QobuzArtistId = qobuzTrack.Performer?.Id.ToString();

        track.QobuzQuality = new QobuzQualityInfo
        {
            BitDepth = qobuzTrack.MaximumBitDepth,
            SampleRate = qobuzTrack.MaximumSamplingRate,
            IsHiRes = qobuzTrack.HiRes,
            IsStreamable = qobuzTrack.Album?.Streamable ?? false,
            IsDownloadable = qobuzTrack.Album?.Downloadable ?? false,
            IsPurchasable = qobuzTrack.Album?.Purchasable ?? false
        };

        if (qobuzTrack.Album != null)
        {
            track.Album ??= new Album(qobuzTrack.Album.Title ?? string.Empty);
            if (qobuzTrack.Album.TracksCount > 0) track.Album.TrackTotal = qobuzTrack.Album.TracksCount;
            track.Album.QobuzId = qobuzTrack.Album.Id;
            track.Album.Label = qobuzTrack.Album.Label?.Name ?? track.Album.Label;
            track.Album.Copyright = qobuzTrack.Album.Label?.Name ?? track.Album.Copyright;
            track.Album.UPC = qobuzTrack.Album.UPC ?? track.Album.UPC;
            track.Album.Barcode = qobuzTrack.Album.Barcode ?? track.Album.Barcode;
            if (qobuzTrack.Album.Genre is { } genre)
            {
                if (EnglishGenreNames.TryGetValue(genre.Id, out var englishName))
                {
                    track.Album.Genre ??= new List<string>();
                    track.Album.Genre = GenreTagAliasNormalizer.DedupeValues(
                        track.Album.Genre.Append(englishName), BlockedGenres);
                }
                else
                {
                    // Never substitute a raw label of unknown language for a missing translation.
                    _logger.LogWarning("Qobuz genre ID {GenreId} has no verified English label; genre was not added for track {TrackId}.",
                        genre.Id, qobuzTrack.Id);
                }
            }

            track.Album.QobuzQuality = track.QobuzQuality;
        }
    }
}
