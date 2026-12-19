using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Download.Identity;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Controllers.Api;
using DeezSpoTag.Web.Services.Audiomack;
using DeezSpoTag.Web.Services.LinkMapping;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Audiomack browse surface: market resolution from the browser timezone,
/// defensive chart/playlist/album parsing (including the invalid-country
/// global-fallback guard), content-link parsing, and the browse API
/// (trending, market hubs, genre charts, tracklists, parse-link, Deezer resolve)
/// against a fake Audiomack backend and a stub identity resolver.
/// </summary>
public sealed class AudiomackBrowseTest
{
    // ------------------------------------------------------------ market

    [Theory]
    [InlineData("Africa/Lagos", "NG")]
    [InlineData("Africa/Nairobi", "KE")]
    [InlineData("Africa/Accra", "GH")]
    [InlineData("Africa/Johannesburg", "ZA")]
    [InlineData("America/New_York", "US")]
    [InlineData("America/Toronto", "CA")]
    [InlineData("America/Mexico_City", "MX")]
    [InlineData("America/Sao_Paulo", "BR")]
    [InlineData("Europe/London", "GB")]
    [InlineData("Europe/Berlin", "DE")]
    [InlineData("Asia/Kolkata", "IN")]
    [InlineData("Asia/Tokyo", "JP")]
    [InlineData("Australia/Sydney", "AU")]
    [InlineData("Pacific/Auckland", "NZ")]
    public void MarketResolver_MapsUnambiguousTimezones(string timeZone, string expectedCountry)
    {
        var resolved = AudiomackMarketResolver.Resolve(timeZone, "GH");

        Assert.Equal(expectedCountry, resolved.CountryCode);
        Assert.Equal(AudiomackMarketResolution.TimezoneSource, resolved.Source);
        Assert.Equal(timeZone, resolved.TimeZone);
    }

    [Theory]
    [InlineData("UTC")]
    [InlineData("Etc/GMT")]
    [InlineData("EST")]
    [InlineData("Not/AZone")]
    [InlineData("")]
    [InlineData(null)]
    public void MarketResolver_FallsBackToConfiguredCountryForAmbiguousZones(string? timeZone)
    {
        var resolved = AudiomackMarketResolver.Resolve(timeZone, "gh");

        Assert.Equal("GH", resolved.CountryCode);
        Assert.Equal(AudiomackMarketResolution.SettingsSource, resolved.Source);
    }

    [Fact]
    public void MarketResolver_DefaultsToUsWhenSettingIsUnusable()
    {
        var resolved = AudiomackMarketResolver.Resolve("UTC", "USA");

        Assert.Equal("US", resolved.CountryCode);
        Assert.Equal(AudiomackMarketResolution.DefaultSource, resolved.Source);
        Assert.Null(AudiomackMarketResolver.NormalizeConfiguredCountry("US1"));
        Assert.Null(AudiomackMarketResolver.NormalizeConfiguredCountry(""));
        Assert.Equal("NG", AudiomackMarketResolver.NormalizeConfiguredCountry(" ng "));
    }

    // ------------------------------------------------------------ links

    [Theory]
    [InlineData("https://audiomack.com/alikiba/song/fallen-angel", "song", "alikiba", "fallen-angel")]
    [InlineData("http://www.audiomack.com/tyla/song/water?foo=bar", "song", "tyla", "water")]
    [InlineData("https://audiomack.com/seyivibezmusic/album/swaguu-9428367", "album", "seyivibezmusic", "swaguu-9428367")]
    [InlineData("https://audiomack.com/johneniibukun/playlist/naija-hits", "playlist", "johneniibukun", "naija-hits")]
    [InlineData("https://audiomack.com/alikiba/fallen-angel", "song", "alikiba", "fallen-angel")]
    public void TryParseAudiomackUrl_AcceptsContentLinks(string url, string type, string artist, string slug)
    {
        Assert.True(AudiomackIdNormalizer.TryParseAudiomackUrl(url, out var link));
        Assert.Equal(type, link.Type);
        Assert.Equal(artist, link.ArtistSlug);
        Assert.Equal(slug, link.Slug);
        Assert.Equal($"https://audiomack.com/{artist}/{type}/{slug}", link.CanonicalUrl);
    }

    [Theory]
    [InlineData("https://audiomack.com/tyla")]
    [InlineData("https://audiomack.com/playlists")]
    [InlineData("https://audiomack.com/genre/rap")]
    [InlineData("https://audiomack.com/tyla/song")]
    [InlineData("https://audiomack.com.evil.example/tyla/song/water")]
    [InlineData("https://evilaudiomack.com/tyla/song/water")]
    [InlineData("https://open.spotify.com/track/abc")]
    [InlineData("")]
    [InlineData(null)]
    public void TryParseAudiomackUrl_RejectsProfilesBrowsePagesAndLookalikes(string? url)
        => Assert.False(AudiomackIdNormalizer.TryParseAudiomackUrl(url, out _));

    [Theory]
    [InlineData("https://audiomack.com/tyla/song/water", ExternalLinkSource.Audiomack)]
    [InlineData("https://www.audiomack.com/tyla/album/tyla", ExternalLinkSource.Audiomack)]
    [InlineData("https://audiomack.com/michael/playlist/bongo-world", ExternalLinkSource.Audiomack)]
    [InlineData("https://audiomack.com/playlists", ExternalLinkSource.Unknown)]
    [InlineData("https://audiomack.com/tyla", ExternalLinkSource.Unknown)]
    [InlineData("https://audiomack.com.evil.example/tyla/song/water", ExternalLinkSource.Unknown)]
    public void Classifier_RecognizesOnlyAudiomackContentLinks(string url, ExternalLinkSource expected)
        => Assert.Equal(expected, ExternalLinkClassifier.Classify(url));

    // ------------------------------------------------------------ parsing

    [Fact]
    public void ParseChartSongsResponse_EnforcesLimitAndRejectsGlobalFallback()
    {
        var results = string.Join(",", Enumerable.Range(1, 25).Select(i =>
            "{\"id\":" + i + ",\"title\":\"Song " + i + "\",\"type\":\"song\",\"artist\":\"Artist " + i +
            "\",\"url_slug\":\"song-" + i + "\",\"duration\":\"180\",\"isrc\":\"USXXX" + i.ToString("D7") +
            "\",\"image\":\"https://i.audiomack.com/a/cover.webp\",\"uploader\":{\"id\":\"9\",\"name\":\"Artist " + i +
            "\",\"url_slug\":\"artist-" + i + "\"}}"));
        var chart = "{\"results\":[" + results + "],\"count\":200}";

        var songs = AudiomackApiClient.ParseChartSongsResponse(chart, limit: 20, out var total);
        Assert.Equal(200, total);
        Assert.Equal(20, songs.Count);
        Assert.Equal("https://audiomack.com/artist-1/song/song-1",
            AudiomackApiClient.BuildCanonicalSongUrl(songs[0]));

        var globalFallback = "{\"results\":[" + results + "],\"count\":6998016}";
        Assert.Empty(AudiomackApiClient.ParseChartSongsResponse(globalFallback, limit: 20, out var globalTotal));
        Assert.Equal(6998016, globalTotal);

        Assert.Empty(AudiomackApiClient.ParseChartSongsResponse("not json", 20, out _));
        Assert.Empty(AudiomackApiClient.ParseChartSongsResponse(null, 20, out _));
    }

    [Fact]
    public void ParsePlaylistSearchResponse_LiftsOwnerAndCanonicalUrl()
    {
        var playlists = AudiomackApiClient.ParsePlaylistSearchResponse(ChartPlaylistsJson, limit: 12, out var total);

        Assert.Equal(200, total);
        Assert.Equal(2, playlists.Count);
        Assert.Equal("Naija Hits", playlists[0].Title);
        Assert.Equal("John", playlists[0].ArtistName);
        Assert.Equal("johneniibukun", playlists[0].ArtistSlug);
        Assert.Equal(50, playlists[0].TrackCount);
        Assert.Equal("https://audiomack.com/johneniibukun/playlist/naija-hits", playlists[0].CanonicalUrl);
        Assert.Empty(AudiomackApiClient.ParsePlaylistSearchResponse("{broken", 12, out _));
    }

    [Fact]
    public void ParseCollectionDetails_PreservesTrackOrderAndMetadata()
    {
        var playlist = AudiomackApiClient.ParseCollectionDetailsResponse(PlaylistDetailsJson, "playlist");
        Assert.NotNull(playlist);
        Assert.Equal("playlist", playlist!.Type);
        Assert.Equal("Naija Hits", playlist.Title);
        Assert.Equal(2, playlist.Tracks.Count);
        Assert.Equal("swagged out", playlist.Tracks[0].Title);
        // Blank flat `album` is filled from the structured album_details object.
        Assert.Equal("SWAGUU", playlist.Tracks[0].Album);
        Assert.Equal("103102510", playlist.Tracks[0].AlbumId);
        Assert.Equal("swaguu-9428367", playlist.Tracks[0].AlbumSlug);
        Assert.Equal("Seyi Vibez", playlist.Tracks[0].AlbumArtist);
        Assert.Equal("seyivibezmusic", playlist.Tracks[0].AlbumArtistSlug);
        Assert.Equal("1200220155705", playlist.Tracks[0].AlbumUpc);
        // Structured details win over a differing flat album string.
        Assert.Equal("Yahoo (Deluxe)", playlist.Tracks[1].Album);
        Assert.Equal("2222", playlist.Tracks[1].AlbumId);
        Assert.Equal("USUYG1851993", playlist.Tracks[0].Isrc);
        Assert.Equal(187, playlist.Tracks[0].DurationSeconds);
        Assert.Equal("https://audiomack.com/folapondis/song/swagged-out-0961528",
            AudiomackApiClient.BuildCanonicalSongUrl(playlist.Tracks[0]));

        var album = AudiomackApiClient.ParseCollectionDetailsResponse(AlbumDetailsJson, "album");
        Assert.NotNull(album);
        Assert.Equal("album", album!.Type);
        Assert.Equal("Seyi Vibez", album.ArtistName);
        Assert.Single(album.Tracks);
        Assert.Equal("Volume", album.Tracks[0].Title);
    }

    [Fact]
    public void GenreCatalog_ContainsOnlyEndpointBackedSlugs()
    {
        Assert.Equal(10, AudiomackGenreCatalog.All.Count);
        Assert.NotNull(AudiomackGenreCatalog.Find("Afrobeats"));
        Assert.Equal("R&B", AudiomackGenreCatalog.Find("rnb")!.DisplayName);
        Assert.Null(AudiomackGenreCatalog.Find("hip-hop"));
        Assert.Null(AudiomackGenreCatalog.Find(""));
        Assert.Null(AudiomackGenreCatalog.Find(null));
    }

    // ------------------------------------------------------------ client + controller

    [Fact]
    public async Task TrendingEndpoint_UsesTimezoneMarketAndCanonicalSongItems()
    {
        var controller = CreateController(new FakeAudiomackBackend());
        var result = await controller.Trending("Africa/Lagos", CancellationToken.None);
        var payload = ReadPayload(result);

        Assert.True(payload.GetProperty("success").GetBoolean());
        Assert.Equal("NG", payload.GetProperty("country").GetString());
        Assert.Equal("timezone", payload.GetProperty("marketSource").GetString());
        var items = payload.GetProperty("sections")[0].GetProperty("items");
        Assert.Equal(3, items.GetArrayLength());
        Assert.Equal("audiomack", items[0].GetProperty("source").GetString());
        Assert.Equal("https://audiomack.com/folapondis/song/swagged-out-0961528", items[0].GetProperty("url").GetString());
        Assert.Equal("USUYG1851993", items[0].GetProperty("isrc").GetString());
        Assert.Equal("What a Feeling", items[0].GetProperty("albumName").GetString());
        Assert.Equal("106635193", items[0].GetProperty("audiomackAlbumId").GetString());
        Assert.Equal("what-a-feeling-123", items[0].GetProperty("audiomackAlbumSlug").GetString());
    }

    [Fact]
    public async Task TrendingEndpoint_FallsBackToConfiguredCountryWithoutTimezone()
    {
        var controller = CreateController(new FakeAudiomackBackend(), "GH");
        var result = await controller.Trending(null, CancellationToken.None);
        var payload = ReadPayload(result);

        Assert.Equal("GH", payload.GetProperty("country").GetString());
        Assert.Equal("settings", payload.GetProperty("marketSource").GetString());
    }

    [Fact]
    public async Task CategoriesEndpoint_ReturnsMarketHubsRatherThanChartPlaylists()
    {
        var controller = CreateController(new FakeAudiomackBackend());
        var kenya = ReadPayload(await controller.Categories("Africa/Nairobi", CancellationToken.None));
        var nigeria = ReadPayload(await controller.Categories("Africa/Lagos", CancellationToken.None));

        Assert.Equal("KE", kenya.GetProperty("country").GetString());
        Assert.Equal(32, kenya.GetProperty("categories").GetArrayLength());
        Assert.Equal("NG", nigeria.GetProperty("country").GetString());
        Assert.Equal(29, nigeria.GetProperty("categories").GetArrayLength());
        var categories = kenya.GetProperty("categories");
        Assert.Equal("1794", categories[0].GetProperty("id").GetString());
        Assert.Equal("Muziki wa Kenya Leo", categories[0].GetProperty("title").GetString());
        Assert.Equal("browse-hub", categories[0].GetProperty("type").GetString());
        Assert.Equal("audiomack", categories[0].GetProperty("source").GetString());
        Assert.Equal("https://i.audiomack.com/254/cover.webp", categories[0].GetProperty("coverUrl").GetString());
    }

    [Fact]
    public async Task HubEndpoint_PreservesCollectionOrderAndNavigatesTypedItems()
    {
        var controller = CreateController(new FakeAudiomackBackend());
        var payload = ReadPayload(await controller.Hub("1794", "Africa/Nairobi", CancellationToken.None));
        Assert.Equal("Muziki wa Kenya Leo", payload.GetProperty("title").GetString());
        var sections = payload.GetProperty("sections");
        Assert.Equal(3, sections.GetArrayLength());
        Assert.Equal("Orodha za Nyimbo", sections[0].GetProperty("title").GetString());
        Assert.Equal("playlist", sections[0].GetProperty("items")[0].GetProperty("type").GetString());
        Assert.Equal("https://audiomack.com/michael/playlist/254", sections[0].GetProperty("items")[0].GetProperty("url").GetString());
        Assert.Equal("track", sections[1].GetProperty("items")[0].GetProperty("type").GetString());
        Assert.Equal("Finale (Album)", sections[1].GetProperty("items")[0].GetProperty("albumName").GetString());
        Assert.Equal("KEABC1234567", sections[1].GetProperty("items")[0].GetProperty("isrc").GetString());
        Assert.Equal(200000, sections[1].GetProperty("items")[0].GetProperty("durationMs").GetInt32());
        Assert.Equal("album", sections[2].GetProperty("items")[0].GetProperty("type").GetString());
        Assert.IsType<BadRequestObjectResult>(await controller.Hub("../1794", "Africa/Nairobi", CancellationToken.None));
        Assert.IsType<NotFoundObjectResult>(await controller.Hub("9999", "Africa/Nairobi", CancellationToken.None));
    }

    [Fact]
    public async Task GenreEndpoint_RejectsUnsupportedGenre()
    {
        var controller = CreateController(new FakeAudiomackBackend());
        var result = await controller.Genre("hip-hop", "Africa/Lagos", CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task TracklistEndpoint_PlaylistKeepsOrderIsrcAndLinks()
    {
        var controller = CreateController(new FakeAudiomackBackend());
        var result = await controller.Tracklist(
            "playlist", null,
            "https://audiomack.com/johneniibukun/playlist/naija-hits",
            CancellationToken.None);
        var payload = ReadPayload(result);

        Assert.True(payload.GetProperty("available").GetBoolean());
        Assert.Equal("Naija Hits", payload.GetProperty("title").GetString());
        var tracks = payload.GetProperty("tracks");
        Assert.Equal(2, tracks.GetArrayLength());
        Assert.Equal("swagged out", tracks[0].GetProperty("title").GetString());
        Assert.Equal("FOLA & Olamide", tracks[0].GetProperty("artist").GetProperty("name").GetString());
        Assert.Equal("USUYG1851993", tracks[0].GetProperty("isrc").GetString());
        Assert.Equal("https://audiomack.com/folapondis/song/swagged-out-0961528", tracks[0].GetProperty("link").GetString());
        Assert.Equal(187, tracks[0].GetProperty("duration").GetInt32());
        Assert.Equal("audiomack", tracks[0].GetProperty("source").GetString());
        Assert.Equal("SWAGUU", tracks[0].GetProperty("album").GetProperty("title").GetString());
        Assert.Equal("103102510", tracks[0].GetProperty("album").GetProperty("audiomack_id").GetString());
        Assert.Equal("swaguu-9428367", tracks[0].GetProperty("album").GetProperty("audiomack_slug").GetString());
        Assert.Equal("Yahoo (Deluxe)", tracks[1].GetProperty("album").GetProperty("title").GetString());
        Assert.Equal("2222", tracks[1].GetProperty("album").GetProperty("audiomack_id").GetString());
        Assert.Equal(1, tracks[0].GetProperty("track_position").GetInt32());
        Assert.Equal(2, tracks[1].GetProperty("track_position").GetInt32());
    }

    [Fact]
    public async Task TracklistEndpoint_AlbumFillsTrackAlbumFromParent()
    {
        var controller = CreateController(new FakeAudiomackBackend());
        var result = await controller.Tracklist(
            "album", null,
            "https://audiomack.com/seyivibezmusic/album/swaguu-9428367",
            CancellationToken.None);
        var payload = ReadPayload(result);

        Assert.Equal("album", payload.GetProperty("type").GetString());
        var tracks = payload.GetProperty("tracks");
        Assert.Single(tracks.EnumerateArray());
        Assert.Equal("SWAGUU", tracks[0].GetProperty("album").GetProperty("title").GetString());
        Assert.Equal("103102510", tracks[0].GetProperty("album").GetProperty("audiomack_id").GetString());
        Assert.Equal(1, tracks[0].GetProperty("track_position").GetInt32());
    }

    [Fact]
    public async Task TracklistEndpoint_SongByIdReturnsSingleTrack()
    {
        var controller = CreateController(new FakeAudiomackBackend());
        var result = await controller.Tracklist("track", "33046465", null, CancellationToken.None);
        var payload = ReadPayload(result);

        Assert.Equal(1, payload.GetProperty("nb_tracks").GetInt32());
        Assert.Equal("Fallen Angel", payload.GetProperty("title").GetString());
        Assert.Equal("ZA40S2401187", payload.GetProperty("tracks")[0].GetProperty("isrc").GetString());
    }

    [Fact]
    public void ParseLinkEndpoint_AcceptsSongAndRejectsProfile()
    {
        var controller = CreateController(new FakeAudiomackBackend());

        var ok = controller.ParseLink("https://audiomack.com/alikiba/song/fallen-angel");
        var payload = ReadPayload(ok);
        Assert.Equal("song", payload.GetProperty("type").GetString());
        Assert.Equal("https://audiomack.com/alikiba/song/fallen-angel", payload.GetProperty("externalUrl").GetString());

        Assert.IsType<BadRequestObjectResult>(controller.ParseLink("https://audiomack.com/alikiba"));
        Assert.IsType<BadRequestObjectResult>(controller.ParseLink("https://example.com/alikiba/song/fallen-angel"));
    }

    [Fact]
    public async Task ResolveDeezer_HydratesSongUrlWhenMetadataMissing()
    {
        var controller = CreateController(new FakeAudiomackBackend());

        var hydrated = ReadPayload(await controller.ResolveDeezer(
            "https://audiomack.com/alikiba/song/fallen-angel", null, null, null, null, null, CancellationToken.None));
        Assert.True(hydrated.GetProperty("available").GetBoolean());
        Assert.Equal("12345", hydrated.GetProperty("deezerId").GetString());
        Assert.Equal("998877", hydrated.GetProperty("deezerAlbumId").GetString());
        Assert.Equal("Fallen Angel (Album)", hydrated.GetProperty("deezerAlbumTitle").GetString());
        Assert.Equal("https://e-cdns-images.dzcdn.net/images/cover/album/250x250-000000-80-0-0.jpg",
            hydrated.GetProperty("deezerAlbumCoverUrl").GetString());

        var unmatched = ReadPayload(await controller.ResolveDeezer(
            "https://audiomack.com/alikiba/song/fallen-angel", "Totally Unknown", "Nobody", null, null, null, CancellationToken.None));
        Assert.False(unmatched.GetProperty("available").GetBoolean());
        Assert.Equal(string.Empty, unmatched.GetProperty("deezerAlbumId").GetString());
        Assert.Equal("no_match", unmatched.GetProperty("reasonCode").GetString());

        var missing = ReadPayload(await controller.ResolveDeezer(
            null, null, null, null, null, null, CancellationToken.None));
        Assert.Equal("missing_metadata", missing.GetProperty("reasonCode").GetString());
    }

    // ------------------------------------------------------------ fixtures & fakes

    private const string ChartSongsJson = """
    {"results":[
      {"id":111773472,"title":"swagged out","type":"song","genre":"afrobeats","artist":"FOLA & Olamide","album":"","album_details":{"id":106635193,"title":"What a Feeling","url_slug":"what-a-feeling-123","artist":"FOLA","uploader_name":"FOLA","uploader_url_slug":"folapondis","upc":"1234567890123"},"url_slug":"swagged-out-0961528","isrc":"USUYG1851993","duration":"187","image":"https://i.audiomack.com/folapondis/6b3541bc47.webp","uploader":{"id":"11979764","name":"FOLA","url_slug":"folapondis"}},
      {"id":222,"title":"Jaiye","type":"song","genre":"afrobeats","artist":"Olamide (feat. FOLA)","url_slug":"jaiye-7656213","isrc":"USXXX1234567","duration":200,"image":"https://i.audiomack.com/olamide/cover.webp","uploader":{"id":"20123133","name":"Olamide","url_slug":"olamide"}},
      {"id":333,"title":"Back 2 U","type":"song","genre":"afrobeats","artist":"Seyi Vibez","url_slug":"back-2-u-7482677","duration":210,"image":"https://i.audiomack.com/seyivibezmusic/cover.webp","uploader":{"id":"1","name":"Seyi Vibez","url_slug":"seyivibezmusic"}}
    ],"count":200}
    """;

    private const string ChartPlaylistsJson = """
    {"results":[
      {"id":51386342,"title":"Naija Hits","type":"playlist","genre":"afrobeats","track_count":50,"url_slug":"naija-hits","image":"https://i.audiomack.com/naija-hits/cover.webp","artist":{"id":"11692617","name":"John","url_slug":"johneniibukun","image":"https://i.audiomack.com/michael/c9b0f46099.webp"},"links":{"self":"https://audiomack.com/johneniibukun/playlist/naija-hits"}},
      {"id":22796288,"title":"Seyi Vibez Essentials","type":"playlist","genre":"afrobeats","track_count":40,"url_slug":"seyi-vibez-essentials","image":"https://i.audiomack.com/seyi/cover.webp","artist":{"id":"2","name":"Jane","url_slug":"jane"}}
    ],"count":200}
    """;

    private const string GenrePlaylistsJson = """
    {"results":[
      {"id":51386342,"title":"Naija Hits","type":"playlist","genre":"afrobeats","track_count":50,"url_slug":"naija-hits","image":"https://i.audiomack.com/genre/cover.webp","artist":{"id":"11692617","name":"John","url_slug":"johneniibukun"}}
    ],"count":200}
    """;

    private const string PlaylistDetailsJson = """
    {"results":{
      "id":51386342,"title":"Naija Hits","type":"playlist","genre":"afrobeats","track_count":2,"url_slug":"naija-hits",
      "image":"https://i.audiomack.com/naija-hits/cover.webp",
      "artist":{"id":"11692617","name":"John","url_slug":"johneniibukun"},
      "links":{"self":"https://audiomack.com/johneniibukun/playlist/naija-hits"},
      "tracks":[
        {"id":"111773472","title":"swagged out","type":"song","artist":"FOLA & Olamide","album":"","album_details":{"id":103102510,"title":"SWAGUU","url_slug":"swaguu-9428367","artist":"Seyi Vibez","uploader_name":"Seyi Vibez","uploader_url_slug":"seyivibezmusic","upc":"1200220155705"},"isrc":"USUYG1851993","duration":"187","image":"https://i.audiomack.com/folapondis/6b3541bc47.webp","url_slug":"swagged-out-0961528","genre":"afrobeats","uploader":{"id":"11979764","name":"FOLA","url_slug":"folapondis"}},
        {"id":"222","title":"Jaiye","type":"song","artist":"Olamide (feat. FOLA)","album":"Yahoo","album_details":{"id":2222,"title":"Yahoo (Deluxe)","url_slug":"yahoo-deluxe-2222","artist":"Olamide","uploader_name":"Olamide","uploader_url_slug":"olamide","upc":"199316822236"},"isrc":"USXXX1234567","duration":"200","image":"https://i.audiomack.com/olamide/cover.webp","url_slug":"jaiye-7656213","genre":"afrobeats","uploader":{"id":"20123133","name":"Olamide","url_slug":"olamide"}}
      ]
    }}
    """;

    private const string AlbumDetailsJson = """
    {"results":{
      "id":103102510,"title":"SWAGUU","type":"album","genre":"afrobeats","url_slug":"swaguu-9428367",
      "image":"https://i.audiomack.com/swaguu/cover.webp","artist":"Seyi Vibez",
      "uploader":{"id":"1","name":"Seyi Vibez","url_slug":"seyivibezmusic"},
      "links":{"self":"https://audiomack.com/seyivibezmusic/album/swaguu-9428367"},
      "tracks":[
        {"id":"555","title":"Volume","type":"song","artist":"Seyi Vibez","album":"","isrc":"USYYY1234567","duration":"180","image":"https://i.audiomack.com/swaguu/cover.webp","url_slug":"volume-0950799","genre":"afrobeats","uploader":{"id":"1","name":"Seyi Vibez","url_slug":"seyivibezmusic"}}
      ]
    }}
    """;

    private const string SongJson = """
    {"results":{
      "id":33046465,"title":"Fallen Angel","type":"song","artist":"Alikiba","album":"","album_details":{"id":4242,"title":"Fallen Angel (Album)","url_slug":"fallen-angel-album-4242","artist":"Alikiba","uploader_name":"Alikiba","uploader_url_slug":"alikiba"},"isrc":"ZA40S2401187","duration":"261",
      "image":"https://i.audiomack.com/alikiba/3e49559bba.webp","url_slug":"fallen-angel","genre":"electronic",
      "uploader":{"id":"16579133","name":"Alikiba","url_slug":"alikiba"}
    }}
    """;

    private static DeezSpoTagSettingsService CreateSettings(string deezerCountry = "GH")
    {
        var settings = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
        var directory = Path.Combine(Path.GetTempPath(), "audiomack-browse-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, "config.json");
        File.WriteAllText(file, "{\"deezerCountry\":\"" + deezerCountry + "\"}");
        typeof(DeezSpoTagSettingsService).GetField("_settingsFilePath", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(settings, file);
        return settings;
    }

    private static AudiomackApiClient CreateClient(FakeAudiomackBackend backend) =>
        new(backend,
            new AudiomackWebCredentialsProvider(backend, NullLogger<AudiomackWebCredentialsProvider>.Instance),
            NullLogger<AudiomackApiClient>.Instance);

    private static AudiomackBrowseApiController CreateController(
        FakeAudiomackBackend backend,
        string deezerCountry = "GH",
        IMemoryCache? cache = null) =>
        new(CreateClient(backend),
            CreateSettings(deezerCountry),
            cache ?? new MemoryCache(new MemoryCacheOptions()),
            new StubIdentityResolver(),
            NullLogger<AudiomackBrowseApiController>.Instance);

    [Fact]
    public async Task HomepageSnapshotsRetainLastChartForOneDay()
    {
        AudiomackHomeBrowseRegistry.Clear();
        var backend = new FakeAudiomackBackend();
        var cache = new RecordingMemoryCache();
        var controller = CreateController(backend, cache: cache);

        await controller.Trending(null, CancellationToken.None);
        Assert.Equal(TimeSpan.FromHours(24), cache.Entries["audiomack:browse:trending:GH"].Ttl);
        await controller.TopPlaylists(null, CancellationToken.None);
        Assert.Equal(TimeSpan.FromHours(24), cache.Entries["audiomack:browse:playlists:GH"].Ttl);
        await controller.Categories(null, CancellationToken.None);
        Assert.Equal(TimeSpan.FromHours(24), cache.Entries["audiomack:browse:hubs:GH"].Ttl);

        // A failed explicit refresh must keep the retained chart readable.
        backend.Fail = true;
        var failed = await controller.Trending(null, CancellationToken.None, refresh: true);
        Assert.Equal(502, Assert.IsAssignableFrom<ObjectResult>(failed).StatusCode);
        var afterFailure = backend.Requests;
        var retained = ReadPayload(await controller.Trending(null, CancellationToken.None));
        Assert.Equal(afterFailure, backend.Requests);
        Assert.True(retained.GetProperty("success").GetBoolean());
    }

    [Fact]
    public async Task BackgroundWorker_WarmsHomepageAndCategoriesAndStops()
    {
        AudiomackHomeBrowseRegistry.Clear();
        var backend = new FakeAudiomackBackend();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var settings = CreateSettings();
        using var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection()
            .AddSingleton(settings)
            .AddSingleton(CreateClient(backend))
            .AddSingleton<IMemoryCache>(cache)
            .AddSingleton<ITrackIdentityResolver>(new StubIdentityResolver())
            .AddSingleton<Microsoft.Extensions.Logging.ILogger<AudiomackBrowseApiController>>(NullLogger<AudiomackBrowseApiController>.Instance)
            .BuildServiceProvider();
        using var worker = new AudiomackBrowseRefreshHostedService(
            services.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
            NullLogger<AudiomackBrowseRefreshHostedService>.Instance);

        await worker.StartAsync(CancellationToken.None);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!cache.TryGetValue("audiomack:browse:trending:GH", out _)
            || !cache.TryGetValue("audiomack:browse:playlists:GH", out _)
            || !cache.TryGetValue("audiomack:browse:hubs:GH", out _))
        {
            await Task.Delay(10, limit.Token);
        }
        await worker.StopAsync(limit.Token);

        var controller = CreateController(backend, cache: cache);
        var before = backend.Requests;
        await controller.Trending(null, CancellationToken.None);
        await controller.TopPlaylists(null, CancellationToken.None);
        await controller.Categories(null, CancellationToken.None);
        Assert.Equal(before, backend.Requests);
    }

    [Fact]
    public async Task EmptyChartRefreshDoesNotReplaceRetainedChart()
    {
        AudiomackHomeBrowseRegistry.Clear();
        var backend = new FakeAudiomackBackend();
        var cache = new RecordingMemoryCache();
        var controller = CreateController(backend, cache: cache);
        await controller.Trending(null, CancellationToken.None);

        backend.EmptyCharts = true;
        var failed = await controller.Trending(null, CancellationToken.None, refresh: true);
        Assert.Equal(502, Assert.IsAssignableFrom<ObjectResult>(failed).StatusCode);

        var state = Assert.Single(AudiomackHomeBrowseRegistry.Snapshot(), item => item.CountryCode == "GH");
        var now = DateTimeOffset.UtcNow;
        Assert.False(state.TrendingSchedule.IsDue(now));
        Assert.True(state.TrendingSchedule.IsDue(now.AddMinutes(1).AddSeconds(5)));

        var afterFailure = backend.Requests;
        var retained = ReadPayload(await controller.Trending(null, CancellationToken.None));
        Assert.Equal(afterFailure, backend.Requests);
        Assert.Equal(3, retained.GetProperty("sections")[0].GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task ConcurrentExplicitRefreshesShareOneUpstreamFetch()
    {
        AudiomackHomeBrowseRegistry.Clear();
        var backend = new FakeAudiomackBackend();
        var controller = CreateController(backend, cache: new RecordingMemoryCache());
        await controller.Trending(null, CancellationToken.None);
        Assert.Equal(1, backend.ChartSongRequests);

        backend.HoldChartSongs = true;
        backend.ChartStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.ChartRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = controller.Trending(null, CancellationToken.None, refresh: true);
        var second = controller.Trending(null, CancellationToken.None, refresh: true);
        await backend.ChartStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(100);
        Assert.Equal(2, backend.ChartSongRequests);
        backend.ChartRelease.TrySetResult();
        var results = await Task.WhenAll(first, second);
        Assert.All(results, result => Assert.Equal(200, Assert.IsAssignableFrom<ObjectResult>(result).StatusCode));
        Assert.Equal(2, backend.ChartSongRequests);
    }

    [Fact]
    public async Task TrackedTimezoneMarketIsRefreshedByBackgroundWorker()
    {
        AudiomackHomeBrowseRegistry.Clear();
        var backend = new FakeAudiomackBackend();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var controller = CreateController(backend, cache: cache);
        await controller.Trending("Africa/Lagos", CancellationToken.None);

        var tracked = Assert.Single(AudiomackHomeBrowseRegistry.Snapshot(), item => item.CountryCode == "NG");
        var now = DateTimeOffset.UtcNow;
        Assert.False(tracked.TrendingSchedule.IsDue(now));
        Assert.True(tracked.PlaylistsSchedule.IsDue(now));
        Assert.True(tracked.CategoriesSchedule.IsDue(now));

        var settings = CreateSettings();
        using var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection()
            .AddSingleton(settings)
            .AddSingleton(CreateClient(backend))
            .AddSingleton<IMemoryCache>(cache)
            .AddSingleton<ITrackIdentityResolver>(new StubIdentityResolver())
            .AddSingleton<Microsoft.Extensions.Logging.ILogger<AudiomackBrowseApiController>>(NullLogger<AudiomackBrowseApiController>.Instance)
            .BuildServiceProvider();
        using var worker = new AudiomackBrowseRefreshHostedService(
            services.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(),
            NullLogger<AudiomackBrowseRefreshHostedService>.Instance);

        await worker.StartAsync(CancellationToken.None);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!cache.TryGetValue("audiomack:browse:playlists:NG", out _)
            || !cache.TryGetValue("audiomack:browse:hubs:NG", out _))
        {
            await Task.Delay(10, limit.Token);
        }
        await worker.StopAsync(limit.Token);
        Assert.True(cache.TryGetValue("audiomack:browse:playlists:NG", out _));
        Assert.True(cache.TryGetValue("audiomack:browse:hubs:NG", out _));
    }

    private static JsonElement ReadPayload(IActionResult result)
    {
        var objectResult = Assert.IsAssignableFrom<ObjectResult>(result);
        var json = JsonSerializer.Serialize(objectResult.Value);
        return JsonDocument.Parse(json).RootElement.Clone();
    }

    private sealed class StubIdentityResolver : ITrackIdentityResolver
    {
        public Task<TrackIdentityResolution> ResolveAsync(TrackIdentityResolutionRequest request, CancellationToken cancellationToken)
        {
            var empty = TrackIdentityResolution.Empty(request);
            var resolved = request.Title?.Contains("Fallen", StringComparison.OrdinalIgnoreCase) == true
                ? empty with
                {
                    DeezerId = "12345",
                    DeezerUrl = "https://www.deezer.com/track/12345",
                    DeezerAlbumId = "998877",
                    DeezerAlbumTitle = "Fallen Angel (Album)",
                    DeezerAlbumCoverUrl = "https://e-cdns-images.dzcdn.net/images/cover/album/250x250-000000-80-0-0.jpg"
                }
                : empty;
            return Task.FromResult(resolved);
        }
    }

    private sealed class FakeAudiomackBackend : IHttpClientFactory
    {
        private const string DiscoveryHtml = "<html><body><script>window.env={};</script></body></html>";

        public int Requests { get; private set; }
        public int ChartSongRequests { get; private set; }
        public bool Fail { get; set; }
        public bool EmptyCharts { get; set; }
        public bool HoldChartSongs { get; set; }
        public TaskCompletionSource ChartStarted { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ChartRelease { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public HttpClient CreateClient(string name) => new(new RoutingHandler(this));

        private async Task<HttpResponseMessage> RespondAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            if (Fail) return new HttpResponseMessage(HttpStatusCode.BadGateway);
            var uri = request.RequestUri!;
            if (uri.Host.Equals("audiomack.com", StringComparison.OrdinalIgnoreCase))
            {
                return Text(DiscoveryHtml, "text/html");
            }

            if (!uri.Host.Equals("api.audiomack.com", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            var segments = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            // segments: v1, ...
            if (segments.Length == 3 && segments[1] == "geo-hubs" && segments[2] == "list-hubs")
            {
                var country = System.Web.HttpUtility.ParseQueryString(uri.Query)["countryCode"];
                var count = country == "KE" ? 32 : 29;
                var hubs = Enumerable.Range(0, count).Select(i => new
                {
                    id = 1794 + i,
                    display_title = i == 0 ? "Muziki wa Kenya Leo" : "Hub " + i,
                    tag = "genre",
                    image_url = "https://i.audiomack.com/254/cover.webp",
                    enabled = true
                });
                return Text(JsonSerializer.Serialize(new { data = new { country, hubs } }));
            }
            if (segments.Length == 3 && segments[1] == "geo-hubs" && segments[2] == "get-hub")
            {
                if (System.Web.HttpUtility.ParseQueryString(uri.Query)["hubId"] != "1794")
                    return Text("""{"data":{"hub":null}}""");
                return Text("""
                    {"data":{"hub":{"display_title":"Muziki wa Kenya Leo","collections":[
                      {"id":340,"type":"playlists","display_title":"Orodha za Nyimbo","items":[{"id":30662035,"type":"playlist","title":"+254","url_slug":"254","image_base":"https://i.audiomack.com/254/cover.webp","artist":{"name":"michael","url_slug":"michael"}}]},
                      {"id":737,"type":"songs","display_title":"Fresh from Kenya","items":[{"id":76270784,"type":"song","title":"Finale","artist":"Bien & Alikiba","url_slug":"finale","duration":"200","isrc":"KEABC1234567","album_details":{"id":5150,"title":"Finale (Album)","url_slug":"finale-album-5150"},"image_base":"https://i.audiomack.com/bien/cover.webp"}]},
                      {"id":741,"type":"albums","display_title":"Albums on Repeat","items":[{"id":80174951,"type":"album","title":"ROTEEN","artist":"Toxic Lyrikali","url_slug":"roteen","uploader":{"name":"Toxic Lyrikali","url_slug":"toxic-lyrikali"}}]},
                      {"id":341,"type":"artists","display_title":"Artists","items":[{"id":67599692,"name":"Toxic Lyrikali","type":"artist"}]}
                    ]}}}
                    """);
            }
            if (segments.Length >= 4 && segments[1].Equals("chart", StringComparison.OrdinalIgnoreCase))
            {
                if (!segments[2].Equals("playlists", StringComparison.OrdinalIgnoreCase))
                {
                    ChartSongRequests++;
                    ChartStarted.TrySetResult();
                    if (HoldChartSongs) await ChartRelease.Task.WaitAsync(cancellationToken);
                    if (EmptyCharts) return Text("""{"results":[],"count":0}""");
                }
                return Text(segments[2].Equals("playlists", StringComparison.OrdinalIgnoreCase) ? ChartPlaylistsJson : ChartSongsJson);
            }

            if (segments.Length >= 5 && segments[2].Equals("chart", StringComparison.OrdinalIgnoreCase))
            {
                return Text(segments[3].Equals("playlists", StringComparison.OrdinalIgnoreCase) ? GenrePlaylistsJson : ChartSongsJson);
            }

            if (segments.Length >= 2 && segments[1].Equals("playlist", StringComparison.OrdinalIgnoreCase))
            {
                return Text(PlaylistDetailsJson);
            }

            if (segments.Length >= 5 && segments[1].Equals("music", StringComparison.OrdinalIgnoreCase)
                && segments[2].Equals("album", StringComparison.OrdinalIgnoreCase))
            {
                return Text(AlbumDetailsJson);
            }

            if (segments.Length >= 3 && segments[1].Equals("music", StringComparison.OrdinalIgnoreCase))
            {
                return Text(SongJson);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Text(string body, string mediaType = "application/json")
            => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, mediaType) };

        private sealed class RoutingHandler : HttpMessageHandler
        {
            private readonly FakeAudiomackBackend _owner;

            public RoutingHandler(FakeAudiomackBackend owner) => _owner = owner;

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return _owner.RespondAsync(request, cancellationToken);
            }
        }
    }
}
