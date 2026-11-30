using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Services.AutoTag;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Microsoft.Extensions.Configuration;

namespace DeezSpoTag.Tests;

[Collection("ArtistAliasGateway")]
public sealed class LastFmAutoTagMatcherTest
{
    [Theory]
    [InlineData("Abbas Kubaff","Chapaa Remix",true,"hip hop")]
    [InlineData("Unrelated Singer","Chapaa Remix",false,"hip hop")]
    [InlineData("Abbas Kubaff","Chapaa Remix (Live)",false,"hip hop")]
    [InlineData("__outage__","Chapaa Remix",false,"hip hop")]
    [InlineData("Abbas Kubaff","Chapaa Remix",false,"azerbaijan")]
    [InlineData("Abbas Kubaff","Chapaa Remix",false,"wrong-artist-fallback")]
    public async Task SavedAliasLookupValidatesReturnedRecording(string returnedArtist,string returnedTitle,bool expected,string tagName)
    {
        var db = Path.Combine(Path.GetTempPath(),$"lastfm-alias-{Guid.NewGuid():N}.db");
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string,string?> { ["ConnectionStrings:Library"]=$"Data Source={db}" }).Build();
        var field = typeof(DeezSpoTag.Services.Library.ArtistAliasGateway).GetField("_service",System.Reflection.BindingFlags.Static|System.Reflection.BindingFlags.NonPublic)!;
        var previous = field.GetValue(null);
        try
        {
            var aliases = new DeezSpoTag.Services.Library.ArtistAliasService(configuration,NullLogger<DeezSpoTag.Services.Library.ArtistAliasService>.Instance);
            await aliases.SaveGroupAsync("Abbas Doobeez",new[] { "Abbas Kubaff" });
            DeezSpoTag.Services.Library.ArtistAliasGateway.Configure(aliases);
            var json=System.Text.Json.JsonSerializer.Serialize(new { toptags = new Dictionary<string,object> {
                ["@attr"]=new { artist=returnedArtist, track=returnedTitle },["tag"]=new[] { new {name=tagName,count=100} } } });
            var handler=returnedArtist == "__outage__"
                ? new StubHandler(Enumerable.Repeat("{\"error\":29}",3))
                : new StubHandler(tagName == "wrong-artist-fallback"
                    ? new[] { "{\"error\":6}",json,"{\"toptags\":{\"@attr\":{\"artist\":\"Unrelated Singer\"},\"tag\":[{\"name\":\"hip hop\",\"count\":100}]}}" }
                    : new[] { "{\"error\":6,\"message\":\"Track not found\"}",json });
            var (matcher,auth)=CreateMatcher(handler);
            await auth.UpdateAsync(state=>state.LastFm=new LastFmAuth { ApiKey="test-key" });
            var result=await matcher.MatchAsync(new AutoTagAudioInfo { Artist="Abbas Doobeez",Title="Chapaa Remix" },new LastFmConfig(),CancellationToken.None);
            Assert.Equal(expected,result is not null);
            if (returnedArtist == "__outage__")
            {
                Assert.Equal(3,handler.RequestUris.Count);
                Assert.All(handler.RequestUris,uri => Assert.Contains("Abbas%20Doobeez",uri.AbsoluteUri));
                return;
            }
            Assert.Equal(tagName is "azerbaijan" or "wrong-artist-fallback" ? 3 : 2,handler.RequestUris.Count);
            Assert.Contains("Abbas%20Kubaff",handler.RequestUris[1].AbsoluteUri);
            if (expected)
            {
                Assert.NotNull(await matcher.MatchAsync(new AutoTagAudioInfo { Artist="Abbas Doobeez",Title="Chapaa Remix" },new LastFmConfig(),CancellationToken.None));
                Assert.Equal(2,handler.RequestUris.Count); // Negative primary cache must not mask the successful alias.
            }
            using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => matcher.MatchAsync(
                new AutoTagAudioInfo { Artist="Abbas Doobeez",Title="Chapaa Remix" },new LastFmConfig(),cancelled.Token));
        }
        finally { field.SetValue(null,previous); Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); File.Delete(db); }
    }

    [Theory]
    [InlineData(1, "percent", true)]
    [InlineData(0, "percent", true)]
    [InlineData(100, "percent", false)]
    [InlineData(.15, null, true)]
    [InlineData(15, "percent", true)]
    [InlineData(1, null, false)]
    public async Task RelativeWeight_RespectsExplicitPercentAndLegacyFractions(double value, string? unit, bool keepsSecondary)
    {
        var handler = new StubHandler("""{"toptags":{"@attr":{"artist":"Cher","track":"Believe"},"tag":[{"name":"pop","count":100},{"name":"rock","count":20}]}}""");
        var (matcher, auth) = CreateMatcher(handler);
        await auth.UpdateAsync(state => state.LastFm = new LastFmAuth { ApiKey = "test-key" });
        var json = System.Text.Json.JsonSerializer.Serialize(new { minRelativeWeight = value, minRelativeWeightUnit = unit });
        var config = System.Text.Json.JsonSerializer.Deserialize<LastFmConfig>(json)!;
        var result = await matcher.MatchAsync(new AutoTagAudioInfo { Artist = "Cher", Title = "Believe" }, config, CancellationToken.None);
        Assert.NotNull(result);
        Assert.Equal(keepsSecondary, result!.Track.Genres.Contains("Rock"));
        if (unit is not null) Assert.Contains("percent", System.Text.Json.JsonSerializer.Serialize(config));
    }

    [Fact]
    public async Task RelativeWeight_CacheSeparatesExplicitOnePercentFromLegacyOne()
    {
        var handler = new StubHandler(Enumerable.Repeat("""{"toptags":{"@attr":{"artist":"Cher","track":"Believe"},"tag":[{"name":"pop","count":100},{"name":"rock","count":20}]}}""", 2));
        var (matcher, auth) = CreateMatcher(handler);
        await auth.UpdateAsync(state => state.LastFm = new LastFmAuth { ApiKey = "test-key" });
        var info = new AutoTagAudioInfo { Artist = "Cher", Title = "Believe" };
        var legacy = await matcher.MatchAsync(info, new LastFmConfig { MinRelativeWeight = 1 }, CancellationToken.None);
        var percent = System.Text.Json.JsonSerializer.Deserialize<LastFmConfig>("""{"minRelativeWeight":1,"minRelativeWeightUnit":"percent"}""")!;
        var current = await matcher.MatchAsync(info, percent, CancellationToken.None);
        Assert.DoesNotContain("Rock", legacy!.Track.Genres);
        Assert.Contains("Rock", current!.Track.Genres);
    }

    [Fact]
    public async Task RelativeWeight_CachePreservesCloseEffectiveThresholds()
    {
        var handler = new StubHandler(Enumerable.Repeat("""{"toptags":{"@attr":{"artist":"Cher","track":"Believe"},"tag":[{"name":"pop","count":100},{"name":"rock","count":20}]}}""", 2));
        var (matcher, auth) = CreateMatcher(handler);
        await auth.UpdateAsync(state => state.LastFm = new LastFmAuth { ApiKey = "test-key" });
        var info = new AutoTagAudioInfo { Artist = "Cher", Title = "Believe" };
        var below = System.Text.Json.JsonSerializer.Deserialize<LastFmConfig>("""{"minRelativeWeight":19.99,"minRelativeWeightUnit":"percent"}""")!;
        var above = System.Text.Json.JsonSerializer.Deserialize<LastFmConfig>("""{"minRelativeWeight":20.01,"minRelativeWeightUnit":"percent"}""")!;
        Assert.Contains("Rock", (await matcher.MatchAsync(info, below, CancellationToken.None))!.Track.Genres);
        Assert.DoesNotContain("Rock", (await matcher.MatchAsync(info, above, CancellationToken.None))!.Track.Genres);
    }

    [Fact]
    public async Task MatchAsync_LoadsCentralCredentialAndClassifiesWeightedTags()
    {
        var handler = new StubHandler("""
        {"toptags":{"@attr":{"artist":"Cher","track":"Believe"},"tag":[
          {"name":"pop","count":100},{"name":"dance pop","count":"70"},
          {"name":"happy","count":50},{"name":"driving","count":40},
          {"name":"female vocalists","count":90},{"name":"british","count":80},
          {"name":"weak tag","count":2}]}}
        """);
        var (matcher, auth) = CreateMatcher(handler);
        await auth.UpdateAsync(state => state.LastFm = new LastFmAuth { ApiKey = "central-key" });

        var result = await matcher.MatchAsync(
            new AutoTagAudioInfo { Artist = "Cher", Title = "Believe" },
            new LastFmConfig { MaxTags = 12, MinTagCount = 10, MinRelativeWeight = .15 },
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(["Pop"], result!.Track.Genres);
        Assert.Equal(["Dance Pop"], result.Track.Styles);
        Assert.Equal("Happy", result.Track.Mood);
        Assert.DoesNotContain(result.Track.Genres, value => value.Contains("British", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("api_key=central-key", handler.RequestUri!.Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MatchAsync_RejectsAutocorrectedNearMissTitle()
    {
        var handler = new StubHandler("""
        {"toptags":{"@attr":{"artist":"Same Artist","track":"Hold Me Closer"},"tag":[{"name":"pop","count":100}]}}
        """);
        var (matcher, auth) = CreateMatcher(handler);
        await auth.UpdateAsync(state => state.LastFm = new LastFmAuth { ApiKey = "central-key" });

        var result = await matcher.MatchAsync(
            new AutoTagAudioInfo { Artist = "Same Artist", Title = "Hold Me Close" },
            new LastFmConfig(), CancellationToken.None);

        Assert.Null(result);
    }

    [Fact]
    public async Task MatchAsync_RejectsAutocorrectedDifferentIdentity()
    {
        var handler = new StubHandler("""
        {"toptags":{"@attr":{"artist":"Different Artist","track":"Believe"},"tag":[{"name":"pop","count":100}]}}
        """);
        var (matcher, auth) = CreateMatcher(handler);
        await auth.UpdateAsync(state => state.LastFm = new LastFmAuth { ApiKey = "central-key" });

        var result = await matcher.MatchAsync(
            new AutoTagAudioInfo { Artist = "Cher", Title = "Believe" },
            new LastFmConfig(), CancellationToken.None);

        Assert.Null(result);
    }

    [Fact]
    public async Task MatchAsync_UsesArtistTagsWhenTrackHasNoUsableTags()
    {
        var handler = new StubHandler([
            """
            {"toptags":{"@attr":{"artist":"Alicios","track":"Example"},"tag":[]}}
            """,
            """
            {"toptags":{"@attr":{"artist":"Alicios"},"tag":[
              {"name":"pop","count":100},{"name":"dance pop","count":75},{"name":"happy","count":50}]}}
            """
        ]);
        var (matcher, auth) = CreateMatcher(handler);
        await auth.UpdateAsync(state => state.LastFm = new LastFmAuth { ApiKey = "central-key" });

        var result = await matcher.MatchAsync(
            new AutoTagAudioInfo { Artist = "Alicios", Title = "Example" },
            new LastFmConfig { MaxTags = 12, MinTagCount = 10, MinRelativeWeight = .15 },
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(["Pop"], result!.Track.Genres);
        Assert.Equal(["Dance Pop"], result.Track.Styles);
        Assert.Equal("Happy", result.Track.Mood);
        // The artist-scope fallback is cached with the same tags, so the second
        // call must return the same result without refetching.
        var cached = await matcher.MatchAsync(new AutoTagAudioInfo { Artist = "Alicios", Title = "Example" },
            new LastFmConfig { MaxTags = 12, MinTagCount = 10, MinRelativeWeight = .15 }, CancellationToken.None);
        Assert.Equal(["Pop"], cached!.Track.Genres);
        Assert.Equal(["Dance Pop"], cached.Track.Styles);
        Assert.Equal(2, handler.RequestUris.Count);
        Assert.Contains("method=track.gettoptags", handler.RequestUris[0].Query, StringComparison.Ordinal);
        Assert.Contains("method=artist.gettoptags", handler.RequestUris[1].Query, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Live")]
    public async Task LiveMatchAsync_UsesSavedCredentialAndLastFmApi()
    {
        if (Environment.GetEnvironmentVariable("LASTFM_LIVE_TEST") != "1") return;

        var repoRoot = Path.GetFullPath(Path.Join(AppContext.BaseDirectory, "../../../../"));
        var workerRoot = Path.Join(repoRoot, "DeezSpoTag.Workers");
        var env = new TestEnvironment { ContentRootPath = workerRoot, WebRootPath = workerRoot };
        var keys = Path.Join(workerRoot, "Data", "security", "data-protection-keys");
        var provider = DataProtectionProvider.Create(new DirectoryInfo(keys), builder => builder.SetApplicationName("DeezSpoTag"));
        var auth = new PlatformAuthService(env, NullLogger<PlatformAuthService>.Instance, provider);
        var saved = await auth.LoadAsync();
        Assert.False(string.IsNullOrWhiteSpace(saved.LastFm?.ApiKey), "No decryptable saved Last.fm API key was available for the live test.");

        var matcher = new LastFmMatcher(new StubFactory(new HttpClientHandler()), auth, NullLogger<LastFmMatcher>.Instance);
        var result = await matcher.MatchAsync(
            new AutoTagAudioInfo { Artist = "Cher", Title = "Believe" },
            new LastFmConfig { MaxTags = 12, MinTagCount = 10, MinRelativeWeight = .15 },
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Contains(result!.Track.Genres, value => value.Equals("Pop", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    [Trait("Category", "Live")]
    public async Task LiveMatchAsync_ExercisesStyleAndMoodClassification()
    {
        if (Environment.GetEnvironmentVariable("LASTFM_LIVE_TEST") != "1") return;
        var (matcher, auth) = CreateLiveMatcher();
        Assert.False(string.IsNullOrWhiteSpace((await auth.LoadAsync()).LastFm?.ApiKey));
        var config = new LastFmConfig { MaxTags = 30, MinTagCount = 1, MinRelativeWeight = 0.01 };

        var style = await matcher.MatchAsync(
            new AutoTagAudioInfo { Artist = "Nirvana", Title = "Smells Like Teen Spirit" }, config, CancellationToken.None);
        var moodCandidates = new[]
        {
            (Artist: "Pharrell Williams", Title: "Happy"),
            (Artist: "Radiohead", Title: "No Surprises"),
            (Artist: "Massive Attack", Title: "Teardrop"),
            (Artist: "The Cure", Title: "Pictures of You")
        };
        AutoTagMatchResult? mood = null;
        foreach (var candidate in moodCandidates)
        {
            var result = await matcher.MatchAsync(
                new AutoTagAudioInfo { Artist = candidate.Artist, Title = candidate.Title }, config, CancellationToken.None);
            if (!string.IsNullOrWhiteSpace(result?.Track.Mood))
            {
                mood = result;
                break;
            }
        }
        Assert.NotEmpty(style?.Track.Styles ?? []);
        Assert.False(string.IsNullOrWhiteSpace(mood?.Track.Mood));
    }

    private static (LastFmMatcher Matcher, PlatformAuthService Auth) CreateLiveMatcher()
    {
        var repoRoot = Path.GetFullPath(Path.Join(AppContext.BaseDirectory, "../../../../"));
        var workerRoot = Path.Join(repoRoot, "DeezSpoTag.Workers");
        var env = new TestEnvironment { ContentRootPath = workerRoot, WebRootPath = workerRoot };
        var keys = Path.Join(workerRoot, "Data", "security", "data-protection-keys");
        var provider = DataProtectionProvider.Create(new DirectoryInfo(keys), builder => builder.SetApplicationName("DeezSpoTag"));
        var auth = new PlatformAuthService(env, NullLogger<PlatformAuthService>.Instance, provider);
        return (new LastFmMatcher(new StubFactory(new HttpClientHandler()), auth, NullLogger<LastFmMatcher>.Instance), auth);
    }

    private static (LastFmMatcher Matcher, PlatformAuthService Auth) CreateMatcher(HttpMessageHandler handler)
    {
        var root = Path.Join(Path.GetTempPath(), $"lastfm-autotag-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var env = new TestEnvironment { ContentRootPath = root, WebRootPath = root };
        var auth = new PlatformAuthService(env, NullLogger<PlatformAuthService>.Instance,
            DataProtectionProvider.Create(new DirectoryInfo(Path.Join(root, "keys"))));
        var matcher = new LastFmMatcher(new StubFactory(handler), auth, NullLogger<LastFmMatcher>.Instance);
        return (matcher, auth);
    }

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, false);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Queue<string> _responses;

        public StubHandler(string json)
            : this([json])
        {
        }

        public StubHandler(IEnumerable<string> responses)
        {
            _responses = new Queue<string>(responses);
        }

        public Uri? RequestUri => RequestUris.LastOrDefault();
        public List<Uri> RequestUris { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri != null)
            {
                RequestUris.Add(request.RequestUri);
            }

            var json = _responses.Count > 0 ? _responses.Dequeue() : "{}";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }

    private sealed class TestEnvironment : IWebHostEnvironment, IAppDataRootOverride
    {
        public string ApplicationName { get; set; } = "DeezSpoTag.Tests";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = string.Empty;
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();

        // Own the data root explicitly: TestConfigRootScope in other suites sets the
        // process-wide config/data env vars, so an ambient root can point at another
        // fixture's temp directory (which it may delete mid-test).
        public string? AppDataRoot => ContentRootPath;
    }
}
