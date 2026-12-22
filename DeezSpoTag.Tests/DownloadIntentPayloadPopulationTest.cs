using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Deezer;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Apple;
using DeezSpoTag.Services.Download.Amazon;
using DeezSpoTag.Services.Download.Qobuz;
using DeezSpoTag.Services.Download.Tidal;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Identity;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

[Collection("Settings Config Isolation")]
public sealed class DownloadIntentPayloadPopulationTest
{
    [Fact]
    public void ShazamOriginSurvivesPayloadPopulationAndRetryWithoutChangingTheCatalogSource()
    {
        var intent = new DownloadIntent { SourceService = "deezer", SourceUrl = "https://www.deezer.com/track/123" };
        var origin = typeof(DownloadIntent).GetProperty("DownloadOrigin");
        Assert.NotNull(origin);
        origin.SetValue(intent, "shazam");
        var payload = new DeezerQueueItem();
        InvokePopulateStandardQueuePayload(payload, intent, 180);
        var payloadOrigin = typeof(EngineQueueItemBase).GetProperty("DownloadOrigin");
        Assert.NotNull(payloadOrigin);
        Assert.Equal("shazam", payloadOrigin.GetValue(payload));
        Assert.Equal("deezer", payload.SourceService);
        var queued = ((DownloadQueueItem)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(DownloadQueueItem))) with { Engine = "deezer", PayloadJson = System.Text.Json.JsonSerializer.Serialize(payload) };
        var restored = (DownloadIntent)typeof(DownloadIntentService).GetMethod("BuildIntentFromQueueItem", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [queued])!;
        Assert.Equal("shazam", origin.GetValue(restored));
        Assert.Equal(payload.SourceUrl, restored.SourceUrl);
    }

    [Fact]
    public void QueuedResolutionIntent_PopulatesIdentityFromThePersistedSourceUrl()
    {
        // The queue row was created from a Deezer availability URL while the page was
        // Qobuz, so the persisted payload carries the Deezer URL but not the Deezer id.
        var queued = (DownloadQueueItem)RuntimeHelpers.GetUninitializedObject(typeof(DownloadQueueItem))
            with
            {
                Engine = "deezer",
                PayloadJson = """{"SourceUrl":"https://www.deezer.com/track/1263531492"}"""
            };
        var method = typeof(DownloadIntentService).GetMethod(
            "BuildIntentForQueuedResolution", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);

        var intent = Assert.IsType<DownloadIntent>(method!.Invoke(null, [queued]));
        Assert.Equal("1263531492", intent.DeezerId);
    }

    [Theory]
    [InlineData("https://www.deezer.com/track/3947110141", "", "Deezer identity unavailable for this track.")]
    [InlineData("https://www.deezer.com/track/3947110141", "3947110141", null)]
    public void DeezerResolvedStepRequiresAnIdNotJustAMatchingUrl(
        string sourceUrl, string deezerId, string? expectedError)
    {
        var method = typeof(DownloadIntentService).GetMethod(
            "ValidateQueuedResolvedIdentity", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);

        var error = (string?)method!.Invoke(null, ["deezer", sourceUrl, deezerId, "", "", "", ""]);
        Assert.Equal(expectedError, error);
    }

    [Theory]
    [InlineData(0, "pending")]
    [InlineData(4, "resolved")]
    public void VisibleMusicQueueResolvesMissingAlbumNumberBeforeDownloading(int albumNumber, string expectedStatus)
    {
        var payload = new TidalQueueItem { Engine = "tidal", SourceUrl = "https://tidal.com/track/123", TidalId = "123",
            ContentType = "stereo", Title = "Song", Artist = "Artist", Album = "Album", Isrc = "TEST00000001",
            Cover = "https://example.test/cover.jpg", DurationSeconds = 180, Position = 37, TrackNumber = albumNumber };
        typeof(DownloadIntentService).GetMethod("ApplyVisiblePayloadResolutionState", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, new object[] { payload });
        Assert.Equal(expectedStatus, payload.ResolutionStatus);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(4, true)]
    public void MusicMetadataWithoutAnAlbumTrackNumberStillRequiresCatalogResolution(int number, bool complete)
    {
        var intent = new DownloadIntent { SourceService = "deezer", ContentType = "stereo", Title = "Song", Artist = "Artist",
            Album = "Album", Isrc = "TEST00000001", Cover = "https://example.test/cover.jpg", DurationMs = 180000, Position = 37,
            TrackNumber = number };
        var method = typeof(DownloadIntentService).GetMethod("HasCompleteIntentMetadata", BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert.Equal(complete, (bool)method.Invoke(null, new object[] { intent })!);
    }

    [Theory]
    [InlineData("stereo", 0)]
    [InlineData("atmos", 0)]
    [InlineData("stereo", 4)]
    [InlineData("atmos", 4)]
    public void QueueAlbumNumberNeverComesFromRecommendationPosition(string contentType, int albumNumber)
    {
        var method = typeof(DownloadIntentService).GetMethod("ApplyIntentMetadataToStereoPayload", BindingFlags.Static | BindingFlags.NonPublic)!;
        foreach (var payload in new EngineQueueItemBase[] { new DeezerQueueItem(), new TidalQueueItem(), new QobuzQueueItem(), new AmazonQueueItem(), new AppleQueueItem() })
        {
            payload.Position = 37;
            payload.ContentType = contentType;
            method.MakeGenericMethod(payload.GetType()).Invoke(null, new object[] { payload,
                new DownloadIntent { Position = 37, TrackNumber = albumNumber } });
            Assert.Equal(albumNumber, payload.TrackNumber);
            Assert.Equal(albumNumber, payload.SpotifyTrackNumber);
            Assert.Equal(37, payload.Position);
        }
    }

    [Fact]
    public void ResolvedCatalogDisplayArtworkSurvivesEveryStandardEngineWithoutBecomingTaggingArtwork()
    {
        var intent = new DownloadIntent { SourceService = "ytmusic", Title = "Song", Artist = "Artist",
            DisplayCoverUrl = "https://static.qobuz.com/images/covers/catalog.jpg", Cover = "" };
        var property = typeof(EngineQueueItemBase).GetProperty("DisplayCoverUrl");
        Assert.NotNull(property);
        foreach (var payload in new EngineQueueItemBase[] {new DeezerQueueItem(),new QobuzQueueItem(),new TidalQueueItem()})
        {
            InvokePopulateStandardQueuePayload(payload,intent,180);
            Assert.Equal(intent.DisplayCoverUrl,property.GetValue(payload));
            Assert.Equal("",payload.Cover);
        }
    }

    [Fact]
    public void QueuePresentationUsesDisplayArtworkWhenTaggingArtworkIsEmpty()
    {
        var payload = new Dictionary<string,object> { ["Cover"] = "", ["cover"] = "",
            ["DisplayCoverUrl"] = "https://static.qobuz.com/images/covers/catalog.jpg" };
        var method=typeof(DeezSpoTag.Web.Controllers.ActivitiesController).GetMethod("NormalizePayloadKeys",BindingFlags.NonPublic|BindingFlags.Static)!;
        method.Invoke(null,[payload]);
        Assert.Equal(payload["DisplayCoverUrl"],payload["cover"]);
        Assert.Equal("",payload["Cover"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void YouTubeArtworkComesOnlyFromAcceptedCatalogIdentity(bool accepted)
    {
        var request = new TrackIdentityResolutionRequest("ytmusic", "https://music.youtube.com/watch?v=_POKM8PhWrA", "Song", "Artist", null, null, 180000);
        var candidate = new PlatformIdentityCandidate("qobuz", "123", "https://www.qobuz.com/track/123", "qobuz", accepted);
        var coverProperty = typeof(PlatformIdentityCandidate).GetProperty("CoverUrl");
        Assert.NotNull(coverProperty);
        coverProperty.SetValue(candidate, "https://static.qobuz.com/images/covers/catalog.jpg");
        var resolution = TrackIdentityResolution.Empty(request) with { Candidates = new[] { candidate } };
        var intent = new DownloadIntent { SourceService = "ytmusic", SourceUrl = request.SourceUrl!,
            Cover = "", DisplayCoverUrl = "https://i.ytimg.com/vi/_POKM8PhWrA/hqdefault.jpg" };
        typeof(DownloadIntentService).GetMethod("ApplyResolvedIdentity", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [intent, resolution]);
        Assert.Equal("", intent.Cover);
        Assert.Equal(accepted ? "https://static.qobuz.com/images/covers/catalog.jpg" : "", intent.DisplayCoverUrl);
    }

    [Fact]
    public void ReusingResolvedIdentitiesPreservesCatalogDisplayAndSelectedTaggingArtwork()
    {
        var request = new TrackIdentityResolutionRequest("ytmusic", "https://music.youtube.com/watch?v=_POKM8PhWrA", "Song", "Artist", null, null, 180000);
        var intent = new DownloadIntent { SourceService = "ytmusic", SourceUrl = request.SourceUrl!,
            Cover = "https://selected-catalog.test/tagging.jpg", DisplayCoverUrl = "https://resolved-catalog.test/queue.jpg" };
        typeof(DownloadIntentService).GetMethod("ApplyResolvedIdentity", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [intent, TrackIdentityResolution.Empty(request)]);
        Assert.Equal("https://selected-catalog.test/tagging.jpg", intent.Cover);
        Assert.Equal("https://resolved-catalog.test/queue.jpg", intent.DisplayCoverUrl);
    }

    [Fact]
    public void YouTubeOrigin_IsPreservedSeparatelyFromDownloadPlatformUrl()
    {
        var intent = new DownloadIntent { SourceService = "ytmusic", SourceUrl = "https://music.youtube.com/watch?v=dQw4w9WgXcQ", Title = "Song", Artist = "Artist", DeezerId = "3466216111" };
        var payload = new DeezerQueueItem();
        InvokePopulateStandardQueuePayload(payload, intent, 180);
        Assert.Equal(intent.SourceUrl, payload.SourceUrl);
        Assert.Equal("https://www.deezer.com/track/3466216111", payload.ResolvedSourceUrl);
        Assert.DoesNotContain("dQw4w9WgXcQ", payload.ResolvedSourceUrl);
    }


    /// <summary>
    /// A resolved YouTube identity survives the whole payload lifecycle: intent population,
    /// JSON queue round-trip, and the explicit dictionary serialization the queue row persists.
    /// All six existing catalogue identities and Apple album/artist/stereo metadata stay intact
    /// alongside it.
    /// </summary>
    [Fact]
    public void YouTubeIdentityRoundTripsThroughIntentMatrixAndQueue()
    {
        var intent = new DownloadIntent
        {
            SourceService = "ytmusic",
            SourceUrl = "https://music.youtube.com/watch?v=dQw4w9WgXcQ",
            Title = "Song",
            Artist = "Artist",
            Album = "Album",
            Isrc = "USAAA1234567",
            SpotifyId = "spotify-1",
            DeezerId = "3466216111",
            AppleId = "apple-1",
            AppleAlbumId = "album-9",
            AppleArtistName = "Artist",
            QobuzId = "7777",
            TidalId = "125064025",
            AmazonId = "B0DIRECTID",
            YouTubeMusicId = "dQw4w9WgXcQ",
            YouTubeMusicUrl = "https://music.youtube.com/watch?v=dQw4w9WgXcQ"
        };
        var payload = new DeezerQueueItem();
        InvokePopulateStandardQueuePayload(payload, intent, 180);

        Assert.Equal("dQw4w9WgXcQ", payload.YouTubeMusicId);
        Assert.Equal("https://music.youtube.com/watch?v=dQw4w9WgXcQ", payload.YouTubeMusicUrl);
        Assert.Equal("spotify-1", payload.SpotifyId);
        Assert.Equal("3466216111", payload.DeezerId);
        Assert.Equal("apple-1", payload.AppleId);
        Assert.Equal("album-9", payload.AppleAlbumId);
        Assert.Equal("7777", payload.QobuzId);
        Assert.Equal("125064025", payload.TidalId);
        Assert.Equal("B0DIRECTID", payload.AmazonId);

        // The queue row's explicit dictionary serialization carries the identity too.
        var queueRow = payload.ToQueuePayload();
        Assert.Equal("dQw4w9WgXcQ", Convert.ToString(queueRow["youtubeMusicId"]));
        Assert.Equal("https://music.youtube.com/watch?v=dQw4w9WgXcQ", Convert.ToString(queueRow["youtubeMusicUrl"]));

        // JSON round-trip through the persisted payload preserves every identity.
        var json = System.Text.Json.JsonSerializer.Serialize(payload);
        var reloaded = System.Text.Json.JsonSerializer.Deserialize<DeezerQueueItem>(json)!;
        Assert.Equal("dQw4w9WgXcQ", reloaded.YouTubeMusicId);
        Assert.Equal("https://music.youtube.com/watch?v=dQw4w9WgXcQ", reloaded.YouTubeMusicUrl);
        Assert.Equal("spotify-1", reloaded.SpotifyId);
        Assert.Equal("3466216111", reloaded.DeezerId);
        Assert.Equal("apple-1", reloaded.AppleId);
        Assert.Equal("album-9", reloaded.AppleAlbumId);
        Assert.Equal("Artist", reloaded.AppleArtistName);
        Assert.Equal("7777", reloaded.QobuzId);
        Assert.Equal("125064025", reloaded.TidalId);
        Assert.Equal("B0DIRECTID", reloaded.AmazonId);
    }

    /// <summary>
    /// Legacy payloads written before the YouTube identity fields existed keep loading with
    /// the same values as before; the new fields default to empty.
    /// </summary>
    [Fact]
    public void LegacyQueuePayloadWithoutYouTubeFieldsStillLoads()
    {
        // A real serialized payload with the new fields removed is a true legacy payload:
        // exactly what rows written before the YouTube identity existed look like.
        var current = new DeezerQueueItem
        {
            Id = "queue-1",
            Title = "Song",
            Artist = "Artist",
            SpotifyId = "spotify-1",
            DeezerId = "3466216111",
            AppleId = "apple-1",
            AppleAlbumId = "album-9",
            AppleArtistName = "Artist",
            QobuzId = "7777",
            TidalId = "125064025",
            AmazonId = "B0DIRECTID",
            YouTubeMusicId = "dQw4w9WgXcQ",
            YouTubeMusicUrl = "https://music.youtube.com/watch?v=dQw4w9WgXcQ"
        };
        using var document = System.Text.Json.JsonDocument.Parse(
            System.Text.Json.JsonSerializer.Serialize(current));
        using var stream = new MemoryStream();
        using (var writer = new System.Text.Json.Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.NameEquals("YouTubeMusicId") || property.NameEquals("YouTubeMusicUrl"))
                {
                    continue;
                }
                property.WriteTo(writer);
            }
            writer.WriteEndObject();
        }
        var legacyJson = System.Text.Encoding.UTF8.GetString(stream.ToArray());

        var reloaded = System.Text.Json.JsonSerializer.Deserialize<DeezerQueueItem>(legacyJson)!;

        Assert.Equal("", reloaded.YouTubeMusicId);
        Assert.Equal("", reloaded.YouTubeMusicUrl);
        Assert.Equal("spotify-1", reloaded.SpotifyId);
        Assert.Equal("3466216111", reloaded.DeezerId);
        Assert.Equal("apple-1", reloaded.AppleId);
        Assert.Equal("album-9", reloaded.AppleAlbumId);
        Assert.Equal("Artist", reloaded.AppleArtistName);
        Assert.Equal("7777", reloaded.QobuzId);
        Assert.Equal("125064025", reloaded.TidalId);
        Assert.Equal("B0DIRECTID", reloaded.AmazonId);
    }

    private static readonly MethodInfo PopulateStandardQueuePayloadMethod =
        typeof(DownloadIntentService).GetMethod(
            "PopulateStandardQueuePayload",
            BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("DownloadIntentService.PopulateStandardQueuePayload not found.");

    private static readonly Type StandardPayloadContextType =
        typeof(DownloadIntentService).GetNestedType("StandardPayloadContext", BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("DownloadIntentService.StandardPayloadContext not found.");

    private static readonly Type PayloadIdentityType =
        typeof(DownloadIntentService).GetNestedType("PayloadIdentity", BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("DownloadIntentService.PayloadIdentity not found.");

    private static readonly Type EnqueueItemContextType =
        typeof(DownloadIntentService).GetNestedType("EnqueueItemContext", BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("DownloadIntentService.EnqueueItemContext not found.");

    private static readonly MethodInfo TryValidateResolvedQueuePayloadMethod =
        typeof(DownloadIntentService).GetMethod(
            "TryValidateResolvedQueuePayload",
            BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("DownloadIntentService.TryValidateResolvedQueuePayload not found.");

    private static readonly MethodInfo CreateManualParityQueueIntentMethod =
        typeof(WatchlistEngine).GetMethod(
            "CreateManualParityQueueIntent",
            BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("WatchlistEngine.CreateManualParityQueueIntent not found.");

    private static readonly MethodInfo ApplyVisiblePayloadResolutionStateMethod =
        typeof(DownloadIntentService).GetMethod(
            "ApplyVisiblePayloadResolutionState",
            BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("DownloadIntentService.ApplyVisiblePayloadResolutionState not found.");

    private static readonly MethodInfo BuildIdentityTargetsForDownloadMethod =
        typeof(DownloadIntentService).GetMethod(
            "BuildIdentityTargetsForDownload",
            BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("DownloadIntentService.BuildIdentityTargetsForDownload not found.");

    private static readonly MethodInfo PopulateLookupIdentitySnapshotMethod =
        typeof(DownloadIntentService).GetMethod(
            "PopulateLookupIdentitySnapshot",
            BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("DownloadIntentService.PopulateLookupIdentitySnapshot not found.");

    [Fact]
    public void DownloadIdentityTargets_AlwaysIncludeEverySupportedMusicPlatform()
    {
        var settings = new DeezSpoTagSettings
        {
            LyricsFallbackOrder = "apple",
            LyricsFallbackEnabled = false
        };

        var targets = Assert.IsAssignableFrom<IEnumerable<string>>(
                BuildIdentityTargetsForDownloadMethod.Invoke(null, [settings, new[] { "deezer" }]))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        Assert.All(
            new[] { "spotify", "deezer", "apple", "qobuz", "tidal", "amazon" },
            platform => Assert.Contains(platform, targets));
    }

    [Fact]
    public void ApplePayload_ReceivesCompleteStereoLookupIdentitySnapshot()
    {
        var payload = new AppleQueueItem { AppleId = "atmos-apple-id" };
        var intent = new DownloadIntent
        {
            Title = "Stereo title",
            Artist = "Stereo artist",
            Album = "Stereo album",
            Isrc = "USABC1234567",
            DurationMs = 201500,
            SpotifyId = "spotify-id",
            DeezerId = "123",
            AppleId = "stereo-apple-id",
            QobuzId = "456",
            TidalId = "789",
            AmazonId = "B087654321"
        };

        PopulateLookupIdentitySnapshotMethod.Invoke(null, [payload, intent, 202]);

        Assert.Equal("atmos-apple-id", payload.AppleId);
        Assert.Equal("stereo-apple-id", payload.LyricsIdentityAppleId);
        Assert.Equal("spotify-id", payload.LyricsIdentitySpotifyId);
        Assert.Equal("123", payload.LyricsIdentityDeezerId);
        Assert.Equal("456", payload.LyricsIdentityQobuzId);
        Assert.Equal("789", payload.LyricsIdentityTidalId);
        Assert.Equal("B087654321", payload.LyricsIdentityAmazonId);
        Assert.Equal(202, payload.LyricsIdentityDurationSeconds);
    }

    [Fact]
    public void ManualVisiblePreResolutionQueueItems_AreInsertedAsQueuedNotResolving()
    {
        var source = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Web/Services/DownloadIntentService.cs"));

        Assert.DoesNotContain("initialStatus: \"resolving\"", source, StringComparison.Ordinal);
        Assert.Contains("initialStatus: \"queued\"", source, StringComparison.Ordinal);
        Assert.Contains("IsPreResolutionPayload(payload)", source, StringComparison.Ordinal);
    }

    [Fact]
    public void PopulateStandardQueuePayload_PreservesPreResolvedDeezerId()
    {
        var payload = new DeezerQueueItem
        {
            DeezerId = "3466216111"
        };
        var intent = new DownloadIntent
        {
            DeezerId = string.Empty,
            Title = "Hot Body",
            Artist = "Ayra Starr"
        };

        InvokePopulateStandardQueuePayload(payload, intent);

        Assert.Equal("3466216111", payload.DeezerId);
    }

    [Fact]
    public void PopulateStandardQueuePayload_UsesIntentDeezerId_WhenPayloadIsEmpty()
    {
        var payload = new DeezerQueueItem();
        var intent = new DownloadIntent
        {
            DeezerId = "3947111201",
            Title = "Ahere",
            Artist = "Willy Paul"
        };

        InvokePopulateStandardQueuePayload(payload, intent);

        Assert.Equal("3947111201", payload.DeezerId);
    }

    [Fact]
    public void PopulateStandardQueuePayload_PreservesCompleteEngineIdentityMatrix()
    {
        var payload = new DeezerQueueItem();
        var intent = new DownloadIntent
        {
            Isrc = "USSM12503434",
            SpotifyId = "4gMgiXfqyzZLMhsksGmbQV",
            DeezerId = "359542303",
            AppleId = "1447452170",
            TidalId = "451457120",
            QobuzId = "123456789",
            AmazonId = "B087654321",
            Title = "break da law",
            Artist = "21 Savage"
        };

        InvokePopulateStandardQueuePayload(payload, intent);

        Assert.Equal(intent.Isrc, payload.Isrc);
        Assert.Equal(intent.SpotifyId, payload.SpotifyId);
        Assert.Equal(intent.DeezerId, payload.DeezerId);
        Assert.Equal(intent.AppleId, payload.AppleId);
        Assert.Equal(intent.TidalId, payload.TidalId);
        Assert.Equal(intent.QobuzId, payload.QobuzId);
        Assert.Equal(intent.AmazonId, payload.AmazonId);
        Assert.Equal(intent.Isrc, payload.LyricsIdentityIsrc);
        Assert.Equal(intent.SpotifyId, payload.LyricsIdentitySpotifyId);
        Assert.Equal(intent.DeezerId, payload.LyricsIdentityDeezerId);
        Assert.Equal(intent.AppleId, payload.LyricsIdentityAppleId);
        Assert.Equal(intent.QobuzId, payload.LyricsIdentityQobuzId);
        Assert.Equal(intent.TidalId, payload.LyricsIdentityTidalId);
        Assert.Equal(intent.AmazonId, payload.LyricsIdentityAmazonId);
        Assert.Equal(intent.Title, payload.LyricsIdentityTitle);
        Assert.Equal(intent.Artist, payload.LyricsIdentityArtist);
    }

    [Theory]
    [InlineData("deezer")]
    [InlineData("apple")]
    [InlineData("tidal")]
    [InlineData("qobuz")]
    [InlineData("amazon")]
    public void VisibleQueuePayload_WithMissingArtwork_RemainsPendingForEveryEngine(string engine)
    {
        var payload = CreatePayload(engine);
        payload.Title = "Track";
        payload.Artist = "Artist";
        payload.Album = "Album";
        payload.Isrc = "USRC17607839";
        payload.DurationSeconds = 240;
        payload.TrackNumber = 4;
        payload.SourceUrl = $"https://example.test/{engine}/track";
        SetDirectIdentity(payload, engine);

        ApplyVisiblePayloadResolutionStateMethod.Invoke(null, new object[] { payload });

        Assert.Equal(QueuePreResolutionPayload.Pending, payload.ResolutionStatus);
    }

    [Theory]
    [InlineData("deezer")]
    [InlineData("apple")]
    [InlineData("tidal")]
    [InlineData("qobuz")]
    [InlineData("amazon")]
    public void VisibleQueuePayload_WithCompleteMetadata_IsResolvedForEveryEngine(string engine)
    {
        var payload = CreatePayload(engine);
        payload.Title = "Track";
        payload.Artist = "Artist";
        payload.Album = "Album";
        payload.Isrc = "USRC17607839";
        payload.Cover = "https://images.example.test/cover.jpg";
        payload.DurationSeconds = 240;
        payload.TrackNumber = 4;
        payload.SourceUrl = $"https://example.test/{engine}/track";
        SetDirectIdentity(payload, engine);

        ApplyVisiblePayloadResolutionStateMethod.Invoke(null, new object[] { payload });

        Assert.Equal(QueuePreResolutionPayload.Resolved, payload.ResolutionStatus);
    }

    private static EngineQueueItemBase CreatePayload(string engine) => engine switch
    {
        "deezer" => new DeezerQueueItem(),
        "apple" => new AppleQueueItem(),
        "tidal" => new TidalQueueItem(),
        "qobuz" => new QobuzQueueItem(),
        "amazon" => new AmazonQueueItem(),
        _ => throw new ArgumentOutOfRangeException(nameof(engine))
    };

    private static void SetDirectIdentity(EngineQueueItemBase payload, string engine)
    {
        switch (engine)
        {
            case "deezer": payload.DeezerId = "1"; break;
            case "apple": payload.AppleId = "1"; break;
            case "tidal": payload.TidalId = "1"; break;
            case "qobuz": payload.QobuzId = "1"; break;
            case "amazon": payload.AmazonId = "B000000001"; break;
        }
    }

    [Fact]
    public void PopulateStandardQueuePayload_DoesNotPersistPreviewLikeMusicDuration()
    {
        var payload = new DeezerQueueItem();
        var intent = new DownloadIntent
        {
            DeezerId = "2370825735",
            Title = "Enjoy",
            Artist = "Jux",
            DurationMs = 51121,
            AppleDurationMs = 51121
        };

        InvokePopulateStandardQueuePayload(payload, intent, durationSeconds: 51);

        Assert.Equal(0, payload.DurationSeconds);
    }

    [Fact]
    public void ResolvedDuration_RecoversMissingIntentDuration_AndSurvivesQueueRestart()
    {
        var request = new DeezSpoTag.Services.Download.Identity.TrackIdentityResolutionRequest(
            "deezer", "https://www.deezer.com/track/4249878541", "Come Over", "Lutan Fyah", null, null, null);
        // A validated Apple recording identity establishes the full duration; the intent had no
        // duration at all (the saved-source condition this repair targets).
        var resolution = DeezSpoTag.Services.Download.Identity.TrackIdentityResolution.Empty(request) with
        {
            AppleId = "386702322",
            AppleDurationMs = 191797,
            DurationMs = 191797
        };
        var intent = new DownloadIntent
        {
            SourceService = "deezer", SourceUrl = request.SourceUrl!, DeezerId = "26428111"
        };
        typeof(DownloadIntentService).GetMethod("ApplyResolvedIdentity", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [intent, resolution]);

        Assert.Equal(191797, intent.DurationMs);
        Assert.Equal(191797, intent.AppleDurationMs);

        // The duration reaches the queue payload and survives a restarted reconstruction.
        var payload = new DeezerQueueItem();
        InvokePopulateStandardQueuePayload(payload, intent, 191);
        Assert.Equal(191, payload.DurationSeconds);
        var json = System.Text.Json.JsonSerializer.Serialize(payload);
        var reloaded = System.Text.Json.JsonSerializer.Deserialize<DeezerQueueItem>(json)!;
        Assert.Equal(191, reloaded.DurationSeconds);
        Assert.Equal(191797, reloaded.AppleDurationMs);
    }

    [Fact]
    public void PreviewLikeDuration_DoesNotOverwriteTrustedAppleDuration()
    {
        var request = new DeezSpoTag.Services.Download.Identity.TrackIdentityResolutionRequest(
            "deezer", "https://www.deezer.com/track/4249878541", "Come Over", "Lutan Fyah", null, null, null);
        // A contradictory preview-length answer (~30s) must not borrow the trusted full Apple
        // duration; the resolver's preview guard rejects it before it reaches the intent.
        var resolution = DeezSpoTag.Services.Download.Identity.TrackIdentityResolution.Empty(request) with
        {
            AppleDurationMs = 191797,
            DurationMs = 30000
        };
        var intent = new DownloadIntent { SourceService = "deezer", SourceUrl = request.SourceUrl! };
        typeof(DownloadIntentService).GetMethod("ApplyResolvedIdentity", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [intent, resolution]);

        // The preview-length answer is not copied as the recording duration; the trusted full
        // Apple duration stays in its own field for a later, validated recovery.
        Assert.Equal(0, intent.DurationMs);
        Assert.Equal(191797, intent.AppleDurationMs);
    }

    [Fact]
    public void AcceptedMatrixIds_OutrankConflictingIntentIds_AndSurviveQueuePayload()
    {
        var request = new DeezSpoTag.Services.Download.Identity.TrackIdentityResolutionRequest(
            "deezer", "https://www.deezer.com/track/111", "Song", "Artist", "Album", "USAAA1234567", 180000);
        var resolution = DeezSpoTag.Services.Download.Identity.TrackIdentityResolution.Empty(request) with
        {
            DeezerId = "999",
            TidalId = "888",
            AmazonId = "B012345678",
            Candidates =
            [
                new DeezSpoTag.Services.Download.Identity.PlatformIdentityCandidate(
                    "deezer", "999", "https://www.deezer.com/track/999", "stored-matrix", true),
                new DeezSpoTag.Services.Download.Identity.PlatformIdentityCandidate(
                    "tidal", "888", "https://tidal.com/browse/track/888", "stored-matrix", true),
                new DeezSpoTag.Services.Download.Identity.PlatformIdentityCandidate(
                    "amazon", "B012345678", "https://music.amazon.com/tracks/B012345678", "stored-matrix", true)
            ]
        };
        var intent = new DownloadIntent
        {
            SourceService = "deezer", SourceUrl = request.SourceUrl!,
            DeezerId = "111", TidalId = "222", AmazonId = "B087654321",
            Title = "Song", Artist = "Artist", DurationMs = 180000
        };

        typeof(DownloadIntentService).GetMethod("ApplyResolvedIdentity", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [intent, resolution]);

        Assert.Equal("999", intent.DeezerId);
        Assert.Equal("888", intent.TidalId);
        Assert.Equal("B012345678", intent.AmazonId);

        var payload = new DeezerQueueItem();
        InvokePopulateStandardQueuePayload(payload, intent, 180);
        Assert.Equal("999", payload.DeezerId);
        Assert.Equal("888", payload.TidalId);
        Assert.Equal("B012345678", payload.AmazonId);
        var json = System.Text.Json.JsonSerializer.Serialize(payload);
        var reloaded = System.Text.Json.JsonSerializer.Deserialize<DeezerQueueItem>(json)!;
        Assert.Equal("999", reloaded.DeezerId);
        Assert.Equal("888", reloaded.TidalId);
        Assert.Equal("B012345678", reloaded.AmazonId);
    }

    [Fact]
    public void AcceptedTidalQualityFacts_SurviveIntentAndQueuePayload()
    {
        var request = new DeezSpoTag.Services.Download.Identity.TrackIdentityResolutionRequest(
            "deezer", "https://www.deezer.com/track/111", "Song", "Artist", "Album", "USAAA1234567", 180000);
        var resolution = DeezSpoTag.Services.Download.Identity.TrackIdentityResolution.Empty(request) with
        {
            TidalId = "888",
            TidalAudioQuality = "LOSSLESS",
            TidalMediaTags = ["LOSSLESS"],
            TidalAudioModes = ["STEREO"],
            Candidates =
            [
                new DeezSpoTag.Services.Download.Identity.PlatformIdentityCandidate(
                    "tidal", "888", "https://tidal.com/browse/track/888", "stored-matrix", true)
            ]
        };
        var intent = new DownloadIntent
        {
            SourceService = "deezer", SourceUrl = request.SourceUrl!,
            DeezerId = "111", TidalId = "222", Title = "Song", Artist = "Artist", DurationMs = 180000
        };

        typeof(DownloadIntentService).GetMethod("ApplyResolvedIdentity", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [intent, resolution]);

        Assert.Equal("888", intent.TidalId);
        Assert.Equal("LOSSLESS", intent.TidalAudioQuality);
        Assert.Equal(["LOSSLESS"], intent.TidalMediaTags);
        Assert.Equal(["STEREO"], intent.TidalAudioModes);

        var payload = new DeezerQueueItem();
        InvokePopulateStandardQueuePayload(payload, intent, 180);
        Assert.Equal("LOSSLESS", payload.TidalAudioQuality);
        Assert.Equal(["LOSSLESS"], payload.TidalMediaTags);
        Assert.Equal(["STEREO"], payload.TidalAudioModes);
        var json = System.Text.Json.JsonSerializer.Serialize(payload);
        var reloaded = System.Text.Json.JsonSerializer.Deserialize<DeezerQueueItem>(json)!;
        Assert.Equal("LOSSLESS", reloaded.TidalAudioQuality);
        Assert.Equal(["LOSSLESS"], reloaded.TidalMediaTags);
        Assert.Equal(["STEREO"], reloaded.TidalAudioModes);
    }

    [Fact]
    public void UnacceptedMatrixIds_DoNotOutrankExistingIntentIds()
    {
        var request = new DeezSpoTag.Services.Download.Identity.TrackIdentityResolutionRequest(
            "deezer", "https://www.deezer.com/track/111", "Song", "Artist", "Album", "USAAA1234567", 180000);
        var resolution = DeezSpoTag.Services.Download.Identity.TrackIdentityResolution.Empty(request) with
        {
            DeezerId = "999",
            Candidates =
            [
                new DeezSpoTag.Services.Download.Identity.PlatformIdentityCandidate(
                    "deezer", "999", "https://www.deezer.com/track/999", "stored-matrix", false, "deezer-unresolved")
            ]
        };
        var intent = new DownloadIntent
        {
            SourceService = "deezer", SourceUrl = request.SourceUrl!,
            DeezerId = "111", Title = "Song", Artist = "Artist", DurationMs = 180000
        };

        typeof(DownloadIntentService).GetMethod("ApplyResolvedIdentity", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [intent, resolution]);

        Assert.Equal("111", intent.DeezerId);
    }

    [Fact]
    public void CreateManualParityQueueIntent_PreservesResolvedMetadata()
    {
        var intent = new DownloadIntent
        {
            SourceService = "apple",
            SourceUrl = "https://music.apple.com/us/song/example/123456789?i=123456789",
            AppleId = "123456789",
            QobuzId = "987654321",
            TidalId = "456789123",
            AmazonId = "B012345678",
            Title = "Resolved Title",
            Artist = "Resolved Artist",
            Album = "Resolved Album",
            AlbumArtist = "Resolved Album Artist",
            Cover = "https://example.test/cover.jpg",
            DurationMs = 185000,
            TrackNumber = 4,
            DiscNumber = 1,
            ReleaseDate = "2024-01-01",
            Genres = new List<string> { "Soul" },
            Composer = "Resolved Composer"
        };

        var result = InvokeCreateManualParityQueueIntent(intent);

        Assert.Equal(intent.Title, result.Title);
        Assert.Equal(intent.Artist, result.Artist);
        Assert.Equal(intent.Album, result.Album);
        Assert.Equal(intent.AlbumArtist, result.AlbumArtist);
        Assert.Equal(intent.Cover, result.Cover);
        Assert.Equal(intent.DurationMs, result.DurationMs);
        Assert.Equal(intent.TrackNumber, result.TrackNumber);
        Assert.Equal(intent.DiscNumber, result.DiscNumber);
        Assert.Equal(intent.ReleaseDate, result.ReleaseDate);
        Assert.Equal(intent.Genres, result.Genres);
        Assert.Equal(intent.Composer, result.Composer);
        Assert.Equal(intent.AppleId, result.AppleId);
        Assert.Equal(intent.QobuzId, result.QobuzId);
        Assert.Equal(intent.TidalId, result.TidalId);
        Assert.Equal(intent.AmazonId, result.AmazonId);
    }

    [Fact]
    public void TryValidateResolvedQueuePayload_RejectsMusicWithoutMetadata()
    {
        var payload = new AppleQueueItem
        {
            AppleId = "205608871",
            SourceUrl = "https://music.apple.com/us/song/example/205608871?i=205608871",
            ContentType = "stereo"
        };
        var context = CreateEnqueueItemContext(
            engine: "apple",
            contentType: "stereo",
            title: string.Empty,
            artist: string.Empty,
            appleTrackId: "205608871");

        var decision = InvokeTryValidateResolvedQueuePayload(payload, context);

        Assert.NotNull(decision);
        Assert.Equal("unresolved_metadata", ReadDecisionProperty(decision!, "ReasonCode"));
    }

    /// <summary>
    /// Visible admission defers the recording match: a pending payload queued from a
    /// bare Deezer URL carries no title/artist yet, and the queue resolver populates
    /// them from the saved Deezer ID before dispatch. Admission must not reject it
    /// as unresolved metadata (the smarttracklist Download Selected regression).
    /// </summary>
    [Fact]
    public void TryValidateResolvedQueuePayload_AllowsPendingDeezerPayloadWithoutMetadata()
    {
        var payload = new DeezerQueueItem
        {
            DeezerId = "1263531492",
            SourceUrl = "https://www.deezer.com/track/1263531492",
            ContentType = "stereo",
            ResolutionStatus = QueuePreResolutionPayload.Pending
        };
        var context = CreateEnqueueItemContext(
            engine: "deezer",
            contentType: "stereo",
            title: string.Empty,
            artist: string.Empty,
            deezerTrackId: "1263531492");

        var decision = InvokeTryValidateResolvedQueuePayload(payload, context);

        Assert.Null(decision);
    }

    /// <summary>
    /// A bare Deezer URL admitted under a non-Deezer preferred engine must still carry
    /// its Deezer ID seed into the pending payload: the seed is what lets the queue
    /// resolver hydrate metadata and run the cross-platform matrix. (Smarttracklist
    /// Download Selected regression: payloads arrived with every platform ID empty.)
    /// </summary>
    [Fact]
    public void BuildVisiblePreResolutionPayload_PersistsDeezerSeedFromSourceUrlUnderQobuzEngine()
    {
        var intent = new DownloadIntent
        {
            SourceService = "deezer",
            SourceUrl = "https://www.deezer.com/track/3528777131"
        };
        var build = typeof(DownloadIntentService).GetMethod(
            "BuildVisiblePreResolutionPayload", BindingFlags.NonPublic | BindingFlags.Static)!;

        var payload = Assert.IsType<QobuzQueueItem>(
            build.Invoke(null, [intent, new DeezSpoTagSettings(), "qobuz", "7", null, null]));

        Assert.Equal("3528777131", payload.DeezerId);
        Assert.Equal(QueuePreResolutionPayload.Pending, payload.ResolutionStatus);
    }

    /// <summary>
    /// Folding the source URL's identity in must never replace an explicitly supplied
    /// Deezer ID: an intent whose saved identity differs from its URL keeps the saved one.
    /// </summary>
    [Fact]
    public void BuildVisiblePreResolutionPayload_ExplicitDeezerIdWinsOverSourceUrl()
    {
        var intent = new DownloadIntent
        {
            SourceService = "deezer",
            SourceUrl = "https://www.deezer.com/track/222",
            DeezerId = "111"
        };
        var build = typeof(DownloadIntentService).GetMethod(
            "BuildVisiblePreResolutionPayload", BindingFlags.NonPublic | BindingFlags.Static)!;

        var payload = Assert.IsType<QobuzQueueItem>(
            build.Invoke(null, [intent, new DeezSpoTagSettings(), "qobuz", "7", null, null]));

        Assert.Equal("111", payload.DeezerId);
    }

    [Fact]
    public void TryValidateResolvedQueuePayload_RejectsDeezerPayloadWithoutDeezerIdentity()
    {
        var payload = new DeezerQueueItem
        {
            Title = "Resolved Title",
            Artist = "Resolved Artist",
            AppleId = "206518504",
            SourceUrl = "https://music.apple.com/us/song/example/206518504?i=206518504",
            ContentType = "stereo"
        };
        var context = CreateEnqueueItemContext(
            engine: "deezer",
            contentType: "stereo",
            title: "Resolved Title",
            artist: "Resolved Artist",
            appleTrackId: "206518504");

        var decision = InvokeTryValidateResolvedQueuePayload(payload, context);

        Assert.NotNull(decision);
        Assert.Equal("unresolved_engine_identity", ReadDecisionProperty(decision!, "ReasonCode"));
    }

    private static void InvokePopulateStandardQueuePayload(
        EngineQueueItemBase payload,
        DownloadIntent intent,
        int durationSeconds = 0)
    {
        var context = Activator.CreateInstance(
            StandardPayloadContextType,
            "https://www.deezer.com/track/3466216111",
            "album",
            "stereo",
            new List<string> { "deezer|1" },
            0,
            new List<FallbackPlanStep>(),
            string.Empty,
            durationSeconds,
            null,
            string.Empty);

        Assert.NotNull(context);
        PopulateStandardQueuePayloadMethod.Invoke(null, new object?[] { payload, intent, context });
    }

    private static DownloadIntent InvokeCreateManualParityQueueIntent(DownloadIntent intent)
    {
        var result = CreateManualParityQueueIntentMethod.Invoke(null, new object?[] { intent });
        return Assert.IsType<DownloadIntent>(result);
    }

    private static object CreateEnqueueItemContext(
        string engine,
        string contentType,
        string title,
        string artist,
        string? deezerTrackId = null,
        string? appleTrackId = null)
    {
        var identity = Activator.CreateInstance(
            PayloadIdentityType,
            null,
            deezerTrackId,
            null,
            null,
            null,
            null,
            null,
            appleTrackId,
            null,
            null,
            null,
            null,
            null,
            engine,
            contentType,
            null,
            title,
            artist,
            artist,
            null,
            Array.Empty<string>(),
            null,
            null,
            null,
            null,
            contentType,
            null);
        Assert.NotNull(identity);

        var context = Activator.CreateInstance(
            EnqueueItemContextType,
            identity,
            new DeezSpoTagSettings(),
            null,
            false,
            null,
            false,
            int.MinValue,
            null,
            false);
        Assert.NotNull(context);
        return context;
    }

    private static object? InvokeTryValidateResolvedQueuePayload<TPayload>(TPayload payload, object context)
        where TPayload : class
    {
        var method = TryValidateResolvedQueuePayloadMethod.MakeGenericMethod(typeof(TPayload));
        return method.Invoke(null, [payload, context]);
    }

    private static string? ReadDecisionProperty(object decision, string propertyName)
    {
        return decision.GetType().GetProperty(propertyName)?.GetValue(decision) as string;
    }

    // ---- Task 1: the saved request selection, not freshly reloaded globals, is the queue snapshot ----

    private static DeezSpoTagSettings CreateDeezerOnlySelection()
    {
        var settings = new DeezSpoTagSettings { Service = "custom" };
        settings.DownloadEngineOrder.Enabled = true;
        foreach (var engine in settings.DownloadEngineOrder.Engines)
        {
            engine.Enabled = string.Equals(engine.Engine, "deezer", StringComparison.OrdinalIgnoreCase);
            foreach (var quality in engine.Qualities)
            {
                quality.Enabled = engine.Enabled;
            }
        }

        return settings;
    }

    [Fact]
    public void ApplySourceSettingsSnapshot_PreservesAnExistingRequestSnapshot()
    {
        // A copied/carried-over item already carries the snapshot captured from its request.
        // Admission must not replace it with global settings or the saved Deezer-only plan
        // becomes "source disabled" on the next retry/restart.
        var requested = CreateDeezerOnlySelection();
        var payload = new DeezerQueueItem
        {
            SourceSettingsSnapshot = QueueSourceSettingsSnapshot.Capture(requested)
        };
        var globals = new DeezSpoTagSettings { Service = "auto" };
        globals.DownloadEngineOrder.Enabled = true;

        var method = typeof(DownloadIntentService)
            .GetMethod("ApplySourceSettingsSnapshot", BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(typeof(DeezerQueueItem));
        method.Invoke(null, new object[] { payload, globals });

        Assert.NotNull(payload.SourceSettingsSnapshot);
        Assert.Equal("custom", payload.SourceSettingsSnapshot!.Service);
        var effective = payload.SourceSettingsSnapshot.ApplyTo(new DeezSpoTagSettings());
        Assert.True(DownloadSourceOrder.IsSourceQualityEnabled(effective, "deezer", "9"));
        Assert.False(DownloadSourceOrder.IsSourceQualityEnabled(effective, "soulseek", "FLAC"));
        Assert.False(DownloadSourceOrder.IsSourceQualityEnabled(effective, "qobuz", "27"));
    }

    [Fact]
    public void SnapshotApplyTo_SavedFallbackSearchCopyGovernsTheMatrixWalk()
    {
        // The saved-plan walk resolves under the snapshot taken at queue time: a saved
        // Fallback Search copy overrides the live setting for the matrix walk,
        // uniformly with every other saved source-selection field.
        var capturedOn = QueueSourceSettingsSnapshot.Capture(new DeezSpoTagSettings { FallbackSearch = true });
        Assert.True(capturedOn.FallbackSearch);
        Assert.True(capturedOn.ApplyTo(new DeezSpoTagSettings { FallbackSearch = false }).FallbackSearch);

        var capturedOff = QueueSourceSettingsSnapshot.Capture(new DeezSpoTagSettings { FallbackSearch = false });
        Assert.False(capturedOff.ApplyTo(new DeezSpoTagSettings { FallbackSearch = true }).FallbackSearch);
    }

    private static void SetIntentServiceField(DownloadIntentService service, string name, object value)
        => typeof(DownloadIntentService).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service, value);

    [Fact]
    public void ApplySourceSettingsSnapshot_PreservesSixStepSelectionAgainstLocalGlobals()
    {
        // The six-step NAS plan (two qualities each for qobuz/tidal/amazon) must survive
        // admission even when local globals have Soulseek enabled and a different ladder.
        var requested = new DeezSpoTagSettings { Service = "custom" };
        requested.DownloadEngineOrder.Enabled = true;
        var requestedSelection = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "qobuz|7", "tidal|HI_RES", "amazon|ULTRA_HD_FLAC",
            "qobuz|6", "tidal|LOSSLESS", "amazon|HD_FLAC"
        };
        foreach (var engine in requested.DownloadEngineOrder.Engines)
        {
            engine.Enabled = requestedSelection.Any(entry => entry.StartsWith(engine.Engine + "|", StringComparison.OrdinalIgnoreCase));
            foreach (var quality in engine.Qualities)
            {
                quality.Enabled = requestedSelection.Contains(engine.Engine + "|" + quality.Quality);
            }
        }

        var payload = new QobuzQueueItem { SourceSettingsSnapshot = QueueSourceSettingsSnapshot.Capture(requested) };
        var globals = new DeezSpoTagSettings { Service = "auto" };
        globals.DownloadEngineOrder.Enabled = true;
        globals.Soulseek.AutomationEnabled = true;

        var method = typeof(DownloadIntentService)
            .GetMethod("ApplySourceSettingsSnapshot", BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(typeof(QobuzQueueItem));
        method.Invoke(null, new object[] { payload, globals });

        var restored = payload.SourceSettingsSnapshot!.ApplyTo(new DeezSpoTagSettings());
        foreach (var entry in requestedSelection)
        {
            var separator = entry.IndexOf('|');
            Assert.True(DownloadSourceOrder.IsSourceQualityEnabled(restored, entry[..separator], entry[(separator + 1)..]));
        }
        Assert.False(DownloadSourceOrder.IsSourceQualityEnabled(restored, "soulseek", "FLAC"));
        Assert.False(DownloadSourceOrder.IsSourceQualityEnabled(restored, "deezer", "9"));
        Assert.False(DownloadSourceOrder.IsSourceQualityEnabled(restored, "qobuz", "27"));
    }

    [Fact]
    public void ApplySourceSettingsSnapshot_PreservesAtmosOnlySelectionAgainstGlobals()
    {
        var requested = new DeezSpoTagSettings { Service = "custom" };
        requested.DownloadEngineOrder.Enabled = true;
        foreach (var engine in requested.DownloadEngineOrder.Engines)
        {
            engine.Enabled = string.Equals(engine.Engine, "tidal", StringComparison.OrdinalIgnoreCase);
            foreach (var quality in engine.Qualities)
            {
                quality.Enabled = engine.Enabled && string.Equals(quality.Quality, "DOLBY_ATMOS", StringComparison.OrdinalIgnoreCase);
            }
        }

        var payload = new TidalQueueItem { SourceSettingsSnapshot = QueueSourceSettingsSnapshot.Capture(requested) };
        var globals = new DeezSpoTagSettings { Service = "auto" };

        var method = typeof(DownloadIntentService)
            .GetMethod("ApplySourceSettingsSnapshot", BindingFlags.NonPublic | BindingFlags.Static)!
            .MakeGenericMethod(typeof(TidalQueueItem));
        method.Invoke(null, new object[] { payload, globals });

        var restored = payload.SourceSettingsSnapshot!.ApplyTo(new DeezSpoTagSettings());
        Assert.True(DownloadSourceOrder.IsSourceQualityEnabled(restored, "tidal", "DOLBY_ATMOS"));
        Assert.False(DownloadSourceOrder.IsSourceQualityEnabled(restored, "tidal", "LOSSLESS"));
        Assert.False(DownloadSourceOrder.IsSourceQualityEnabled(restored, "qobuz", "27"));
    }

    [Fact]
    public async Task EnqueueSnapshot_PersistsEffectiveSelectionAgainstGlobalSettings()
    {
        var root = System.IO.Path.Join(System.IO.Path.GetTempPath(), "snapshot-effective-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var settingsService = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
            var globals = settingsService.LoadSettings();
            globals.Service = "auto";
            globals.DownloadEngineOrder.Enabled = true; // globals explicitly disagree with the request
            settingsService.SaveSettings(globals);

            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Queue"] = "Data Source=" + System.IO.Path.Join(root, "queue.db") + ";Pooling=False"
                })
                .Build();
            var repository = new DownloadQueueRepository(configuration, NullLogger<DownloadQueueRepository>.Instance);
            var service = (DownloadIntentService)RuntimeHelpers.GetUninitializedObject(typeof(DownloadIntentService));
            SetIntentServiceField(service, "_settingsService", settingsService);
            SetIntentServiceField(service, "_queueRepository", repository);

            var effective = CreateDeezerOnlySelection();
            var payload = new DeezerQueueItem
            {
                Id = "snap-effective-1",
                DeezerId = "123",
                Title = "Track",
                Artist = "Artist",
                Album = "Album",
                Isrc = "USAAA1234567",
                SourceUrl = "https://www.deezer.com/track/123",
                ContentType = "stereo",
                DurationSeconds = 180,
                DestinationFolderId = 17
            };
            payload.FallbackPlan = new List<FallbackPlanStep> { new("step-0", "deezer", "9", Array.Empty<string>(), "direct_url") };
            payload.AutoIndex = 0;

            // The enqueue path must hand the effective (request) settings to the context; before the
            // fix the context reloaded globals and persisted those as the snapshot.
            var buildContext = typeof(DownloadIntentService)
                .GetMethod("BuildEnqueueItemContext", BindingFlags.NonPublic | BindingFlags.Instance)!
                .MakeGenericMethod(typeof(DeezerQueueItem));
            var context = buildContext.Invoke(service, new object?[] { payload, null, false, null, effective })!;

            var insert = typeof(DownloadIntentService)
                .GetMethod("InsertQueueItemAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
                .MakeGenericMethod(typeof(DeezerQueueItem));
            await (Task)insert.Invoke(service, new object?[] { payload, context, "queued", CancellationToken.None })!;

            var stored = await repository.GetByUuidAsync(payload.Id, CancellationToken.None);
            Assert.NotNull(stored);
            var revived = System.Text.Json.JsonSerializer.Deserialize<DeezerQueueItem>(stored!.PayloadJson!)!;
            Assert.NotNull(revived.SourceSettingsSnapshot);
            Assert.Equal("custom", revived.SourceSettingsSnapshot!.Service);
            var restored = revived.SourceSettingsSnapshot.ApplyTo(new DeezSpoTagSettings());
            Assert.True(DownloadSourceOrder.IsSourceQualityEnabled(restored, "deezer", "9"));
            Assert.False(DownloadSourceOrder.IsSourceQualityEnabled(restored, "soulseek", "FLAC"));
            Assert.Equal("deezer", Assert.Single(revived.FallbackPlan).Engine, ignoreCase: true);
            Assert.Equal(17, stored.DestinationFolderId);
        }
        finally { System.IO.Directory.Delete(root, true); }
    }


    // ---- Task 5: the full accepted identity matrix survives SQLite restart and retry advance ----

    private const string MatrixYouTubeUrl = "https://music.youtube.com/watch?v=dQw4w9WgXcQ";
    private const string MatrixResolvedUrl = "https://www.deezer.com/track/3466216111";

    /// <summary>
    /// A real resolved YouTube-origin queue item is persisted through the SQLite queue repository,
    /// reloaded, advanced past its failed delivering engine with the existing fallback coordinator,
    /// and reloaded again. Every accepted identity, the exact source video and the resolved
    /// delivering URL must survive both transitions unchanged.
    /// </summary>
    [Fact]
    public async Task YouTubeOriginMatrix_SurvivesSqliteReloadAndFailedEngineAdvance()
    {
        var root = System.IO.Path.Join(System.IO.Path.GetTempPath(), "yt-matrix-sqlite-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var settingsService = new DeezSpoTagSettingsService(NullLogger<DeezSpoTagSettingsService>.Instance);
            var settings = settingsService.LoadSettings();
            settings.FallbackSearch = true;
            settingsService.SaveSettings(settings);

            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Queue"] = "Data Source=" + System.IO.Path.Join(root, "queue.db") + ";Pooling=False"
                })
                .Build();
            var repository = new DownloadQueueRepository(configuration, NullLogger<DownloadQueueRepository>.Instance);

            var intent = new DownloadIntent
            {
                SourceService = "ytmusic",
                SourceUrl = MatrixYouTubeUrl,
                Title = "Song",
                Artist = "Artist",
                Album = "Album",
                Isrc = "USAAA1234567",
                SpotifyId = "spotify-1",
                DeezerId = "3466216111",
                AppleId = "apple-1",
                AppleAlbumId = "album-9",
                AppleArtistName = "Artist",
                QobuzId = "7777",
                TidalId = "125064025",
                AmazonId = "B0DIRECTID",
                YouTubeMusicId = "dQw4w9WgXcQ",
                YouTubeMusicUrl = MatrixYouTubeUrl
            };
            var payload = new QobuzQueueItem
            {
                Id = "yt-matrix-sqlite-1",
                Engine = "qobuz",
                SourceService = "ytmusic",
                Quality = "27",
                ContentType = "stereo",
                AutoIndex = 0
            };
            InvokePopulateStandardQueuePayload(payload, intent, 180);
            payload.FallbackPlan = new List<FallbackPlanStep>
            {
                new("step-0", "qobuz", "27", Array.Empty<string>(), "isrc"),
                new("step-1", "deezer", "9", Array.Empty<string>(), "direct_url")
            };

            // The queue-resolution fixture keeps the exact YouTube origin as SourceUrl and the
            // matched delivering URL separately in ResolvedSourceUrl.
            Assert.Equal(MatrixYouTubeUrl, payload.SourceUrl);
            Assert.Equal(MatrixResolvedUrl, payload.ResolvedSourceUrl);

            await repository.EnqueueAsync(new DownloadQueueItem(
                Id: 0, QueueUuid: payload.Id, Engine: payload.Engine, ArtistName: payload.Artist,
                TrackTitle: payload.Title, Isrc: payload.Isrc, DeezerTrackId: payload.DeezerId,
                DeezerAlbumId: null, DeezerArtistId: null, SpotifyTrackId: null,
                SpotifyAlbumId: null, SpotifyArtistId: null, AppleTrackId: null,
                AppleAlbumId: null, AppleArtistId: null, DurationMs: 180000,
                DestinationFolderId: null, QualityRank: null, QueueOrder: null,
                Status: "running", PayloadJson: System.Text.Json.JsonSerializer.Serialize(payload),
                Progress: 0, Downloaded: 0, Failed: 0, Error: null,
                CreatedAt: DateTimeOffset.UtcNow, UpdatedAt: DateTimeOffset.UtcNow));

            var first = await ReloadMatrixAsync(repository, payload.Id);
            AssertMatrix(first, MatrixYouTubeUrl, MatrixResolvedUrl);

            var catalog = new DeezSpoTag.Services.Apple.AppleMusicCatalogService(
                new NotFoundHttpClientFactory(), settingsService,
                NullLogger<DeezSpoTag.Services.Apple.AppleMusicCatalogService>.Instance,
                new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()));
            var coordinator = new EngineFallbackCoordinator(
                repository, settingsService,
                new DeezSpoTag.Services.Download.Utils.DeezerIsrcResolver(
                    null!, NullLogger<DeezSpoTag.Services.Download.Utils.DeezerIsrcResolver>.Instance),
                new EngineFallbackSearchService(catalog, NullLogger<EngineFallbackSearchService>.Instance),
                new NullActivityLogWriter());

            // qobuz failed; the real coordinator advances the saved plan to the next engine.
            Assert.True(await coordinator.TryAdvanceAsync(first.Id, "qobuz", first, CancellationToken.None));
            Assert.Equal("deezer", first.Engine, ignoreCase: true);

            var second = await ReloadMatrixAsync(repository, payload.Id);
            // Advancing legitimately repoints SourceUrl at the new delivering engine and may
            // re-mark resolution; the persisted row must match that advanced state exactly while
            // the exact YouTube origin and every accepted identity stay untouched.
            AssertMatrix(second, first.SourceUrl, first.ResolvedSourceUrl);
            Assert.Equal(first.ResolvedEngine, second.ResolvedEngine);
            Assert.Equal(first.ResolutionStatus, second.ResolutionStatus);
            Assert.Equal(first.SourceUrl, second.SourceUrl);
            Assert.NotEqual(MatrixYouTubeUrl, second.SourceUrl);
            Assert.False(string.Equals("ytmusic", second.Engine, StringComparison.OrdinalIgnoreCase));
            Assert.False(string.Equals("ytmusic", second.SourceService, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            System.IO.Directory.Delete(root, true);
        }
    }

    private static async Task<QobuzQueueItem> ReloadMatrixAsync(DownloadQueueRepository repository, string uuid)
    {
        var stored = await repository.GetByUuidAsync(uuid, CancellationToken.None);
        Assert.NotNull(stored);
        var payload = System.Text.Json.JsonSerializer.Deserialize<QobuzQueueItem>(stored!.PayloadJson!)!;
        Assert.NotNull(payload);
        return payload;
    }

    private static void AssertMatrix(QobuzQueueItem payload, string sourceUrl, string resolvedUrl)
    {
        Assert.Equal("dQw4w9WgXcQ", payload.YouTubeMusicId);
        Assert.Equal(MatrixYouTubeUrl, payload.YouTubeMusicUrl);
        Assert.Equal("spotify-1", payload.SpotifyId);
        Assert.Equal("3466216111", payload.DeezerId);
        Assert.Equal("apple-1", payload.AppleId);
        Assert.Equal("album-9", payload.AppleAlbumId);
        Assert.Equal("Artist", payload.AppleArtistName);
        Assert.Equal("7777", payload.QobuzId);
        Assert.Equal("125064025", payload.TidalId);
        Assert.Equal("B0DIRECTID", payload.AmazonId);
        Assert.Equal(sourceUrl, payload.SourceUrl);
        Assert.Equal(resolvedUrl, payload.ResolvedSourceUrl);
    }

    private sealed class NotFoundHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new NotFoundHandler());

        private sealed class NotFoundHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        }
    }

    private sealed class NullActivityLogWriter : IActivityLogWriter
    {
        public void Info(string message) { }

        public void Warn(string message) { }

        public void Error(string message) { }
    }
}
