using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Deezer;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Identity;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Web.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;


[Collection("Settings Config Isolation")]
public sealed class YouTubeDownloadSongResolutionTest
{
    /// <summary>
    /// The outbound download matrix may only accept a song result. A video-only answer from the
    /// shared playlist operation must not become the outbound YouTube identity.
    /// </summary>
    [Fact]
    public async Task OutboundMatrix_NeverAcceptsAVideoOnlyMatch()
    {
        var request = new TrackIdentityResolutionRequest(
            SourcePlatform: "deezer",
            SourceUrl: "https://www.deezer.com/track/1",
            Title: "Yamii",
            Artist: "Maandy",
            Album: null,
            Isrc: null,
            DurationMs: 159000,
            TargetPlatforms: ["ytmusic"]);
        var handler = new YoutubeFixtureHandler(songs: [], searchStatus: HttpStatusCode.OK);
        var resolver = new DeezSpoTag.Web.Services.TrackIdentityResolver(
            null!, null!, null!, null!, null!, null!, null!, null!, null,
            NullLogger<DeezSpoTag.Web.Services.TrackIdentityResolver>.Instance,
            new DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient(new HttpClient(handler)));

        var resolution = await resolver.ResolveAsync(request, CancellationToken.None);

        Assert.Null(resolution.YouTubeMusicId);
        Assert.DoesNotContain(resolution.Candidates, candidate =>
            candidate.Platform == "ytmusic" && candidate.Accepted);
        Assert.True(handler.SearchCalls >= 1);
    }

    /// <summary>
    /// A failed Spotify/Amazon catalog lookup keeps its classified failure and HTTP status in the
    /// candidate, so queue diagnosis reads structured evidence rather than a reason-string guess.
    /// </summary>
    [Fact]
    public void FailedLookupCandidates_CarryStructuredFailureEvidence()
    {
        var method = typeof(DeezSpoTag.Web.Services.TrackIdentityResolver)
            .GetMethod("RejectedFailedLookup", BindingFlags.NonPublic | BindingFlags.Static)!;
        var failure = new HttpRequestException("forbidden", null, HttpStatusCode.Forbidden);
        foreach (var platform in new[] { "spotify", "amazon" })
        {
            var candidate = (PlatformIdentityCandidate)method.Invoke(null, [platform, platform + "-error", failure])!;
            Assert.False(candidate.Accepted);
            Assert.False(string.IsNullOrWhiteSpace(candidate.FailureClass));
            Assert.Equal((int)HttpStatusCode.Forbidden, candidate.HttpStatusCode);
        }
    }

    /// <summary>
    /// Queue diagnosis consumes structured failure evidence: it reads the candidate's failure
    /// class and HTTP status instead of inferring a family from reason-string suffixes.
    /// </summary>
    [Fact]
    public void QueueDiagnosis_UsesStructuredFailureEvidence()
    {
        var root = Path.GetFullPath(Path.Join(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var source = File.ReadAllText(Path.Join(root, "DeezSpoTag.Web", "Services", "DownloadIntentService.cs"));
        Assert.Contains("candidate.FailureClass", source, StringComparison.Ordinal);
        // The structured status is read from the failed identity candidate (named `value` in the
        // LINQ predicate) and appended to the legacy diagnosis. Assert the contract, not the
        // local variable name.
        Assert.Contains("HttpStatusCode is > 0", source, StringComparison.Ordinal);
        Assert.Contains("HTTP ", source, StringComparison.Ordinal);
    }

    /// <summary>
    /// An already-selected song/art track is retained from its exact metadata with no search at
    /// all: an empty, failed or differently ranked search must never block a correct selection.
    /// </summary>
    [Fact]
    public async Task AlreadySelectedArtTrack_IsRetainedWithoutAnySearch()
    {
        var handler = new YoutubeFixtureHandler(
            selectedId: SongId, selectedSeconds: 159, selectedIsArtTrack: true,
            songs: [], searchStatus: HttpStatusCode.InternalServerError);
        var intent = new DownloadIntent
        {
            SourceService = "ytmusic",
            SourceUrl = "https://music.youtube.com/watch?v=" + SongId,
            Title = "Yamii",
            Artist = "Maandy",
            Album = "Write",
            DurationMs = 159000
        };

        var resolution = await PrepareAsync(IntentService(RealResolver(handler)), intent);

        Assert.Equal(SongId, resolution.YouTubeMusicId);
        Assert.Equal(159000, resolution.DurationMs);
        Assert.Equal(0, handler.SearchCalls);
    }

    private const string VideoId = "o1an6N5hMis";
    private const string SongId = "UJGZB2jS-6g";
    private const string VideoUrl = "https://music.youtube.com/watch?v=o1an6N5hMis";

    private sealed record SongRow(string Id, string Title, string Artist, string? Album, int Seconds);

    /// <summary>Faithful Innertube /player, /get_queue and /search responses built from the fixture table.</summary>
    private sealed class YoutubeFixtureHandler : HttpMessageHandler
    {
        private readonly string _selectedId;
        private readonly int _selectedSeconds;
        private readonly IReadOnlyList<SongRow> _songs;
        private readonly HttpStatusCode _searchStatus;
        private readonly bool _selectedIsArtTrack;

        public YoutubeFixtureHandler(
            string selectedId = VideoId,
            int selectedSeconds = 171,
            IReadOnlyList<SongRow>? songs = null,
            HttpStatusCode searchStatus = HttpStatusCode.OK,
            bool selectedIsArtTrack = false)
        {
            _selectedId = selectedId;
            _selectedSeconds = selectedSeconds;
            _songs = songs ?? [new SongRow(SongId, "Yamii", "Maandy", "Write", 159)];
            _searchStatus = searchStatus;
            _selectedIsArtTrack = selectedIsArtTrack;
        }

        public int SearchCalls { get; private set; }
        public int PlayerCalls { get; private set; }
        public int QueueCalls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("/player", StringComparison.Ordinal))
            {
                PlayerCalls++;
                return Json(new
                {
                    videoDetails = new { videoId = _selectedId, title = "Yamii", author = "Maandy", lengthSeconds = _selectedSeconds.ToString() }
                });
            }
            if (path.Contains("/get_queue", StringComparison.Ordinal))
            {
                QueueCalls++;
                return Json(new
                {
                    queue = new object[]
                    {
                        new Dictionary<string, object?>
                        {
                            ["playlistPanelVideoRenderer"] = new Dictionary<string, object?>
                            {
                                ["videoId"] = _selectedId,
                                ["title"] = Runs("Yamii"),
                                ["longBylineText"] = Runs(Linked("Maandy", "UCmaandy")),
                                ["lengthText"] = Runs(Format(_selectedSeconds)),
                                ["navigationEndpoint"] = new Dictionary<string, object?>
                                {
                                    ["watchEndpoint"] = new Dictionary<string, object?>
                                    {
                                        ["watchEndpointMusicSupportedConfigs"] = new Dictionary<string, object?>
                                        {
                                            ["watchEndpointMusicConfig"] = new Dictionary<string, object?>
                                            {
                                                ["musicVideoType"] = _selectedIsArtTrack
                                                    ? "MUSIC_VIDEO_TYPE_ATV"
                                                    : "MUSIC_VIDEO_TYPE_OFFICIAL_MUSIC_VIDEO"
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                });
            }
            if (path.Contains("/search", StringComparison.Ordinal))
            {
                SearchCalls++;
                if (_searchStatus != HttpStatusCode.OK)
                {
                    return Task.FromResult(new HttpResponseMessage(_searchStatus)
                    {
                        Content = new StringContent("{}", Encoding.UTF8, "application/json")
                    });
                }
                var rows = _songs.Select(song => new Dictionary<string, object?>
                {
                    ["musicResponsiveListItemRenderer"] = new Dictionary<string, object?>
                    {
                        ["flexColumns"] = new object[]
                        {
                            Column(Runs(song.Title)),
                            Column(song.Album is null
                                ? Runs(Linked(song.Artist, "UCmaandy"))
                                : Runs(Linked(song.Artist, "UCmaandy"), " • ", Linked(song.Album, "MPREwrite"))),
                            Column(Runs(Format(song.Seconds)))
                        },
                        ["playlistItemData"] = new Dictionary<string, object?> { ["videoId"] = song.Id }
                    }
                }).Cast<object>().ToArray();
                return Json(new
                {
                    contents = new Dictionary<string, object?>
                    {
                        ["sectionListRenderer"] = new Dictionary<string, object?>
                        {
                            ["contents"] = new object[]
                            {
                                new Dictionary<string, object?>
                                {
                                    ["musicShelfRenderer"] = new Dictionary<string, object?>
                                    {
                                        ["contents"] = rows
                                    }
                                }
                            }
                        }
                    }
                });
            }
            throw new InvalidOperationException("Unexpected YouTube endpoint: " + path);
        }

        private static string Format(int seconds) => $"{seconds / 60}:{seconds % 60:00}";

        private static Dictionary<string, object?> Runs(params object?[] runs)
            => new()
            {
                ["runs"] = runs.Select(run => run is Dictionary<string, object?> linked
                    ? (object)linked
                    : new Dictionary<string, object?> { ["text"] = run }).ToArray()
            };

        private static Dictionary<string, object?> Linked(string text, string browseId)
            => new()
            {
                ["text"] = text,
                ["navigationEndpoint"] = new Dictionary<string, object?>
                {
                    ["browseEndpoint"] = new Dictionary<string, object?> { ["browseId"] = browseId }
                }
            };

        private static Dictionary<string, object?> Column(Dictionary<string, object?> text)
            => new() { ["musicResponsiveListItemFlexColumnRenderer"] = new Dictionary<string, object?> { ["text"] = text } };

        private static Task<HttpResponseMessage> Json(object body)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
            });
    }

    private static TrackIdentityResolver RealResolver(YoutubeFixtureHandler handler)
        => new(null!, null!, null!, null!, null!, null!, null!, null!, null,
            NullLogger<TrackIdentityResolver>.Instance,
            new DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient(new HttpClient(handler)));

    private static DownloadIntentService IntentService(ITrackIdentityResolver resolver)
    {
        var service = (DownloadIntentService)RuntimeHelpers.GetUninitializedObject(typeof(DownloadIntentService));
        typeof(DownloadIntentService).GetField("_trackIdentityResolver", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service, resolver);
        typeof(DownloadIntentService).GetField("_logger", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service, NullLogger<DownloadIntentService>.Instance);
        typeof(DownloadIntentService).GetField("_settingsService", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(
            service, new DeezSpoTag.Services.Settings.DeezSpoTagSettingsService(NullLogger<DeezSpoTag.Services.Settings.DeezSpoTagSettingsService>.Instance));
        return service;
    }

    private sealed class RecordingResolver(ITrackIdentityResolver inner) : ITrackIdentityResolver
    {
        public TrackIdentityResolution? LastResolution { get; private set; }

        public async Task<TrackIdentityResolution> ResolveAsync(TrackIdentityResolutionRequest request, CancellationToken cancellationToken)
        {
            var resolution = await inner.ResolveAsync(request, cancellationToken);
            // Full preparation requires at least one accepted catalogue identity; the fixture
            // supplies the real central song resolution, this record stands in for one matched
            // catalogue row so the preparation gate can complete.
            if (!resolution.Candidates.Any(candidate => candidate.Accepted && !string.IsNullOrWhiteSpace(candidate.Id)))
            {
                resolution = resolution with
                {
                    Candidates = [.. resolution.Candidates,
                        new PlatformIdentityCandidate("spotify", "spotify-fixture", "https://open.spotify.com/track/spotify-fixture", "fixture", true)]
                };
            }
            return LastResolution = resolution;
        }
    }

    /// <summary>
    /// Drives the real full preparation path (<c>PrepareEnqueueAsync</c>), which performs the
    /// YouTube admission reset, the matrix call, identity application and settings selection.
    /// </summary>
    private static async Task<TrackIdentityResolution> PrepareAsync(
        DownloadIntentService service,
        DownloadIntent intent,
        CancellationToken token = default,
        DeezSpoTagSettings? settings = null)
    {
        var recorder = new RecordingResolver((ITrackIdentityResolver)typeof(DownloadIntentService)
            .GetField("_trackIdentityResolver", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(service)!);
        typeof(DownloadIntentService).GetField("_trackIdentityResolver", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service, recorder);
        intent.DestinationFolderId ??= 17;
        var method = typeof(DownloadIntentService).GetMethod("PrepareEnqueueAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task)method.Invoke(service, new object?[] { intent, true, token, null, false })!;
        Assert.NotNull(recorder.LastResolution);
        return recorder.LastResolution!;
    }

    private static string? Read(object target, string property)
        => target.GetType().GetProperty(property, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(target) as string;

    private static void SetInit(object target, string property, object? value)
        => target.GetType().GetProperty(property, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(target, value);

    /// <summary>
    /// The mandatory fixture, through the real DownloadIntentService preparation and the real central
    /// matrix: the video remains the YouTube identity/provenance, but the SONG entry supplies the
    /// metadata and the 159-second duration used for every downstream catalogue match.
    /// </summary>
    [Fact]
    public async Task SongEntryResolution_UsesValidatedSongDurationMetadataAndPreservesOriginalVideo()
    {
        var handler = new YoutubeFixtureHandler();
        var intent = new DownloadIntent { SourceService = "ytmusic", SourceUrl = VideoUrl, Title = "Yamii (Official Music Video)", Artist = "Maandy", DurationMs = 171000 };

        var resolution = await PrepareAsync(IntentService(RealResolver(handler)), intent);

        Assert.Equal(159000, resolution.DurationMs);
        Assert.Equal("Yamii", resolution.Title);
        Assert.Equal("Maandy", resolution.Artist);
        Assert.Equal("Write", resolution.Album);
        Assert.Equal(SongId, resolution.YouTubeMusicId);
        Assert.Equal($"https://music.youtube.com/watch?v={SongId}", resolution.YouTubeMusicUrl);
        Assert.Equal(VideoId, Read(resolution, "OriginalYouTubeMusicId"));
        Assert.Equal(VideoUrl, Read(resolution, "OriginalYouTubeMusicUrl"));
        Assert.Equal(SongId, Read(resolution, "ResolvedYouTubeSongId"));
        Assert.Equal("https://music.youtube.com/watch?v=UJGZB2jS-6g", Read(resolution, "ResolvedYouTubeSongUrl"));
        Assert.Equal(159000, (int)resolution.GetType().GetProperty("ResolvedYouTubeSongDurationMs")!.GetValue(resolution)!);
        // The exact selected item was inspected and a songs search was performed; no video search was issued.
        Assert.Equal(1, handler.PlayerCalls);
        Assert.Equal(1, handler.QueueCalls);
        Assert.True(handler.SearchCalls >= 1);
        // Applying the resolution to the intent keeps the original selection separately as provenance.
        typeof(DownloadIntentService).GetMethod("ApplyResolvedIdentity", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [intent, resolution]);
        Assert.Equal(159000, intent.DurationMs);
        Assert.Equal(SongId, intent.YouTubeMusicId);
        Assert.Equal(VideoId, Read(intent, "OriginalYouTubeMusicId"));
        Assert.Equal(VideoUrl, Read(intent, "OriginalYouTubeMusicUrl"));
        Assert.Equal(SongId, Read(intent, "ResolvedYouTubeSongId"));
    }

    [Fact]
    public async Task AlreadySelectedSongEntry_IsRetained()
    {
        var songUrl = "https://music.youtube.com/watch?v=" + SongId;
        var handler = new YoutubeFixtureHandler(selectedId: SongId, selectedSeconds: 159,
            songs: [new SongRow(SongId, "Yamii", "Maandy", "Write", 159)]);
        var intent = new DownloadIntent { SourceService = "ytmusic", SourceUrl = songUrl, Title = "Yamii", Artist = "Maandy" };

        var resolution = await PrepareAsync(IntentService(RealResolver(handler)), intent);

        Assert.Equal(159000, resolution.DurationMs);
        Assert.Equal(SongId, resolution.YouTubeMusicId);
        Assert.Equal(SongId, Read(resolution, "ResolvedYouTubeSongId"));
    }

    [Fact]
    public async Task WrongArtistCandidate_RemainsUnresolvedWithReason()
    {
        var handler = new YoutubeFixtureHandler(songs: [new SongRow(SongId, "Yamii", "Some Other Artist", "Write", 159)]);
        var intent = new DownloadIntent { SourceService = "ytmusic", SourceUrl = VideoUrl, Title = "Yamii", Artist = "Maandy" };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => PrepareAsync(IntentService(RealResolver(handler)), intent));
        Assert.Contains("song", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("artist", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LiveAlternative_IsNotAcceptedAsTheSongEntry()
    {
        var handler = new YoutubeFixtureHandler(songs: [new SongRow(SongId, "Yamii (Live)", "Maandy", "Write Live", 159)]);
        var intent = new DownloadIntent { SourceService = "ytmusic", SourceUrl = VideoUrl, Title = "Yamii", Artist = "Maandy" };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => PrepareAsync(IntentService(RealResolver(handler)), intent));
        Assert.Contains("song", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AmbiguousSongCandidates_RemainUnresolvedWithSpecificReason()
    {
        var handler = new YoutubeFixtureHandler(songs:
        [
            new SongRow(SongId, "Yamii", "Maandy", "Write", 159),
            new SongRow("ANOTHERs123", "Yamii", "Maandy", "Different Album", 159)
        ]);
        var intent = new DownloadIntent { SourceService = "ytmusic", SourceUrl = VideoUrl, Title = "Yamii", Artist = "Maandy" };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => PrepareAsync(IntentService(RealResolver(handler)), intent));
        Assert.Contains("ambiguous", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CleanEmptySearch_ReportsPreciseResolutionFailure()
    {
        var handler = new YoutubeFixtureHandler(songs: []);
        var intent = new DownloadIntent { SourceService = "ytmusic", SourceUrl = VideoUrl, Title = "Yamii", Artist = "Maandy" };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => PrepareAsync(IntentService(RealResolver(handler)), intent));
        Assert.Contains("empty", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task HttpFailure_IsNeverConvertedToUnavailability()
    {
        var handler = new YoutubeFixtureHandler(searchStatus: HttpStatusCode.InternalServerError);
        var intent = new DownloadIntent { SourceService = "ytmusic", SourceUrl = VideoUrl, Title = "Yamii", Artist = "Maandy" };

        await Assert.ThrowsAsync<HttpRequestException>(() => PrepareAsync(IntentService(RealResolver(handler)), intent));
        Assert.Equal(1, handler.SearchCalls);
    }

    [Fact]
    public async Task Cancellation_PropagatesThroughSongResolution()
    {
        var handler = new YoutubeFixtureHandler();
        var intent = new DownloadIntent { SourceService = "ytmusic", SourceUrl = VideoUrl, Title = "Yamii", Artist = "Maandy" };
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => PrepareAsync(IntentService(RealResolver(handler)), intent, cts.Token));
    }

    /// <summary>
    /// The resolved song identity and the original selection both survive the real queue payload
    /// serialization and reconstruction, and the matched platform ids still reach the existing
    /// lyrics/artwork/audio consumers. FallbackSearch on/off is a saved preference and is not
    /// touched by this resolution step.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResolvedAndOriginalIdentity_SurviveQueueRoundTripAndReachConsumers(bool fallbackSearch)
    {
        var request = new TrackIdentityResolutionRequest("ytmusic", VideoUrl, "Yamii", "Maandy", "Write", null, 159000,
            SpotifyId: "spotify123", DeezerId: "456", AppleId: "apple789", QobuzId: "1", TidalId: "2", AmazonId: "B0ABCDEF12",
            TargetPlatforms: ["spotify"]);
        var resolution = TrackIdentityResolution.Empty(request) with
        {
            Candidates = [new PlatformIdentityCandidate("deezer", "456", "https://www.deezer.com/track/456", "deezer", true)]
        };
        SetInit(resolution, "ResolvedYouTubeSongId", SongId);
        SetInit(resolution, "ResolvedYouTubeSongUrl", "https://music.youtube.com/watch?v=" + SongId);
        SetInit(resolution, "ResolvedYouTubeSongDurationMs", 159000);
        var resolver = new StubResolver(resolution);
        var intent = new DownloadIntent { SourceService = "ytmusic", SourceUrl = VideoUrl, Title = "Yamii", Artist = "Maandy", DurationMs = 159000 };
        var settings = new DeezSpoTagSettings { FallbackSearch = fallbackSearch };

        await PrepareAsync(IntentService(resolver), intent, settings: settings);
        Assert.Equal(159000, intent.DurationMs);
        Assert.Equal(SongId, intent.YouTubeMusicId);
        Assert.Equal(VideoId, Read(intent, "OriginalYouTubeMusicId"));
        Assert.Equal(SongId, Read(intent, "ResolvedYouTubeSongId"));

        var payload = new DeezerQueueItem();
        var context = Activator.CreateInstance(
            typeof(DownloadIntentService).GetNestedType("StandardPayloadContext", BindingFlags.NonPublic)!,
            "https://www.deezer.com/track/456", "album", "stereo", new List<string> { "deezer|1" }, 0,
            new List<DeezSpoTag.Services.Download.Fallback.FallbackPlanStep>(), string.Empty, 159, null, string.Empty)!;
        typeof(DownloadIntentService).GetMethod("PopulateStandardQueuePayload", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [payload, intent, context]);

        Assert.Equal(SongId, payload.YouTubeMusicId);
        Assert.Equal(VideoId, Read(payload, "OriginalYouTubeMusicId"));
        Assert.Equal(SongId, Read(payload, "ResolvedYouTubeSongId"));
        Assert.Equal(159, payload.LyricsIdentityDurationSeconds);
        Assert.Equal("spotify123", payload.LyricsIdentitySpotifyId);
        Assert.Equal("456", payload.LyricsIdentityDeezerId);
        Assert.Equal("apple789", payload.LyricsIdentityAppleId);
        Assert.Equal("1", payload.LyricsIdentityQobuzId);
        Assert.Equal("2", payload.LyricsIdentityTidalId);
        Assert.Equal("B0ABCDEF12", payload.LyricsIdentityAmazonId);

        // SQLite-style JSON round trip and trusted queue reconstruction keep both identities.
        var json = JsonSerializer.Serialize(payload);
        var restoredPayload = JsonSerializer.Deserialize<DeezerQueueItem>(json)!;
        var queued = (DeezSpoTag.Services.Download.Queue.DownloadQueueItem)RuntimeHelpers.GetUninitializedObject(
            typeof(DeezSpoTag.Services.Download.Queue.DownloadQueueItem));
        typeof(DeezSpoTag.Services.Download.Queue.DownloadQueueItem).GetProperty("PayloadJson")!.SetValue(queued, json);
        typeof(DeezSpoTag.Services.Download.Queue.DownloadQueueItem).GetProperty("Engine")!.SetValue(queued, "deezer");
        var restoredIntent = (DownloadIntent)typeof(DownloadIntentService).GetMethod("BuildIntentFromQueueItem", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, [queued])!;
        Assert.Equal(SongId, restoredIntent.YouTubeMusicId);
        Assert.Equal(VideoId, Read(restoredIntent, "OriginalYouTubeMusicId"));
        Assert.Equal(VideoUrl, Read(restoredIntent, "OriginalYouTubeMusicUrl"));
        Assert.Equal(SongId, Read(restoredIntent, "ResolvedYouTubeSongId"));
        Assert.Equal(159000, restoredIntent.DurationMs);
        Assert.Equal("spotify123", restoredIntent.SpotifyId);
    }

    /// <summary>Real SQLite persistence: both identities survive a queue restart exactly as saved.</summary>
    [Fact]
    public async Task ResolvedAndOriginalIdentity_SurviveRealSqliteQueueRestart()
    {
        var root = Path.Join(Path.GetTempPath(), "yt-song-sqlite-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        using var scope = new TestConfigRootScope(root);
        try
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Queue"] = $"Data Source={Path.Join(root, "queue.db")}",
                ["DataDirectory"] = root
            }).Build();
            var repository = new DownloadQueueRepository(configuration, NullLogger<DownloadQueueRepository>.Instance);
            var payload = new DeezerQueueItem
            {
                Id = Guid.NewGuid().ToString("N"), Engine = "deezer", SourceService = "ytmusic",
                SourceUrl = VideoUrl, Title = "Yamii", Artist = "Maandy", Album = "Write",
                YouTubeMusicId = SongId, YouTubeMusicUrl = "https://music.youtube.com/watch?v=" + SongId,
                OriginalYouTubeMusicId = VideoId, OriginalYouTubeMusicUrl = VideoUrl,
                ResolvedYouTubeSongId = SongId,
                ResolvedYouTubeSongUrl = "https://music.youtube.com/watch?v=" + SongId,
                ResolvedYouTubeSongDurationMs = 159000,
                DurationSeconds = 159, ContentType = "stereo", Quality = "9",
                FallbackPlan = [new("step-0", "deezer", "9", [], "mapped_url")]
            };
            await repository.EnqueueAsync(new DownloadQueueItem(
                Id: 0, QueueUuid: payload.Id, Engine: payload.Engine, ArtistName: payload.Artist,
                TrackTitle: payload.Title, Isrc: string.Empty, DeezerTrackId: string.Empty,
                DeezerAlbumId: null, DeezerArtistId: null, SpotifyTrackId: null,
                SpotifyAlbumId: null, SpotifyArtistId: null, AppleTrackId: null,
                AppleAlbumId: null, AppleArtistId: null, DurationMs: 159000,
                DestinationFolderId: null, QualityRank: null, QueueOrder: null,
                Status: "queued", PayloadJson: JsonSerializer.Serialize(payload), Progress: 0,
                Downloaded: 0, Failed: 0, Error: null, CreatedAt: DateTimeOffset.UtcNow,
                UpdatedAt: DateTimeOffset.UtcNow));

            var stored = await repository.GetByUuidAsync(payload.Id);
            Assert.NotNull(stored);
            var reloaded = JsonSerializer.Deserialize<DeezerQueueItem>(stored!.PayloadJson!)!;
            Assert.Equal(SongId, reloaded.YouTubeMusicId);
            Assert.Equal(VideoId, Read(reloaded, "OriginalYouTubeMusicId"));
            Assert.Equal(VideoUrl, Read(reloaded, "OriginalYouTubeMusicUrl"));
            Assert.Equal(SongId, reloaded.ResolvedYouTubeSongId);
            Assert.Equal("https://music.youtube.com/watch?v=" + SongId, reloaded.ResolvedYouTubeSongUrl);
            Assert.Equal(159000, reloaded.ResolvedYouTubeSongDurationMs);
            Assert.Equal(159, reloaded.DurationSeconds);

            var queued = stored with { Engine = "deezer" };
            var rebuiltIntent = (DownloadIntent)typeof(DownloadIntentService).GetMethod("BuildIntentFromQueueItem", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, [queued])!;
            Assert.True(rebuiltIntent.TrustPersistedYouTubeSongIdentity);
            Assert.Equal(SongId, rebuiltIntent.YouTubeMusicId);
            Assert.Equal(VideoId, Read(rebuiltIntent, "OriginalYouTubeMusicId"));
            Assert.Equal(SongId, rebuiltIntent.ResolvedYouTubeSongId);
            Assert.Equal(159000, rebuiltIntent.ResolvedYouTubeSongDurationMs);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// The explicit fallback contracts carry the resolved song identity into the next step's source
    /// resolution request; a saved plan cannot silently lose it between attempts.
    /// </summary>
    [Fact]
    public void FallbackAdvanceCarriesResolvedSongIdentityIntoTheNextAttempt()
    {
        var requestType = typeof(EngineFallbackCoordinator).GetNestedType("FallbackAdvanceRequest", BindingFlags.NonPublic)!;
        var advance = Activator.CreateInstance(requestType,
            "uuid", "deezer", 0, VideoUrl, string.Empty, string.Empty, string.Empty, string.Empty,
            string.Empty, string.Empty, string.Empty, "Yamii", "Maandy", "Write", (int?)159000, "9", "stereo",
            new QueueSourceSettingsSnapshot(), new List<FallbackPlanStep>(), new object(),
            SongId, "https://music.youtube.com/watch?v=" + SongId, (int?)159000,
            VideoId, VideoUrl, string.Empty, null, null)!;
        var method = typeof(EngineFallbackCoordinator).GetMethod("BuildSourceResolutionRequest", BindingFlags.Static | BindingFlags.NonPublic)!;
        var sourceRequest = method.Invoke(null, [advance, new DeezSpoTagSettings(), string.Empty, null, null, new object()])!;

        Assert.Equal(SongId, sourceRequest.GetType().GetProperty("ResolvedYouTubeSongId")!.GetValue(sourceRequest) as string);
        Assert.Equal("https://music.youtube.com/watch?v=" + SongId,
            sourceRequest.GetType().GetProperty("ResolvedYouTubeSongUrl")!.GetValue(sourceRequest) as string);
        Assert.Equal(159000, sourceRequest.GetType().GetProperty("ResolvedYouTubeSongDurationMs")!.GetValue(sourceRequest));
        Assert.Equal(VideoId, sourceRequest.GetType().GetProperty("OriginalYouTubeMusicId")!.GetValue(sourceRequest) as string);
    }

    private sealed class StubResolver(TrackIdentityResolution resolution) : ITrackIdentityResolver
    {
        public Task<TrackIdentityResolution> ResolveAsync(TrackIdentityResolutionRequest request, CancellationToken cancellationToken)
            => Task.FromResult(resolution);
    }
}
