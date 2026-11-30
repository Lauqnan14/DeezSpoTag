using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Services.CoverPort;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Caller-level proof for the CoverSourceErrorPolicy extraction: the real cover sources,
/// backed by a native HTTP fake, must keep the previous failure/timeout/cancellation behavior.
/// </summary>
public sealed class CoverSourceCallerErrorTest
{
    private static readonly CoverSearchQuery Query = new("Test Artist", "Test Album");

    private static readonly CoverSearchQuery DeezerQuery = new(
        "Test Artist", "Test Album", DeezerUrl: "https://www.deezer.com/album/12345");

    [Theory]
    [InlineData(CoverSourceName.CoverArtArchive)]
    [InlineData(CoverSourceName.Deezer)]
    [InlineData(CoverSourceName.Discogs)]
    [InlineData(CoverSourceName.Itunes)]
    [InlineData(CoverSourceName.LastFm)]
    public async Task ProviderError_ReturnsNoCandidatesWithoutThrowing(CoverSourceName source)
    {
        using var fixture = new SourceFixture(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var candidates = await fixture.Create(source).SearchAsync(QueryFor(source), CancellationToken.None);
        Assert.Empty(candidates);
    }

    [Theory]
    [InlineData(CoverSourceName.CoverArtArchive)]
    [InlineData(CoverSourceName.Deezer)]
    [InlineData(CoverSourceName.Discogs)]
    [InlineData(CoverSourceName.Itunes)]
    [InlineData(CoverSourceName.LastFm)]
    public async Task InternalTimeout_ReturnsNoCandidatesWithoutThrowing(CoverSourceName source)
    {
        using var fixture = new SourceFixture(_ => throw new OperationCanceledException("internal budget"));
        var candidates = await fixture.Create(source).SearchAsync(QueryFor(source), CancellationToken.None);
        Assert.Empty(candidates);
    }

    [Theory]
    [InlineData(CoverSourceName.CoverArtArchive)]
    [InlineData(CoverSourceName.Deezer)]
    [InlineData(CoverSourceName.Discogs)]
    [InlineData(CoverSourceName.Itunes)]
    [InlineData(CoverSourceName.LastFm)]
    public async Task UserCancellation_PropagatesThroughEveryCaller(CoverSourceName source)
    {
        using var fixture = new SourceFixture(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => fixture.Create(source).SearchAsync(QueryFor(source), cts.Token));
    }

    [Fact]
    public async Task MalformedProviderBody_ReturnsNoCandidatesWithoutThrowing()
    {
        using var fixture = new SourceFixture(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("not json")
        });
        var candidates = await fixture.Itunes.SearchAsync(Query, CancellationToken.None);
        Assert.Empty(candidates);
    }

    [Fact]
    public async Task SuccessfulMatching_StillReturnsRankedCandidates()
    {
        using var fixture = new SourceFixture(request => request.Method == HttpMethod.Head
            ? new HttpResponseMessage(HttpStatusCode.OK)
            : new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"results":[{"artistName":"Test Artist","collectionName":"Test Album","artworkUrl100":"https://example.test/art/100x100bb.jpg"}]}""")
            });
        var candidates = await fixture.Itunes.SearchAsync(Query, CancellationToken.None);
        Assert.NotEmpty(candidates);
        Assert.All(candidates, candidate => Assert.Equal(CoverSourceName.Itunes, candidate.Source));
    }

    [Fact]
    public async Task SecondSource_ProviderError_AlsoReturnsNoCandidates()
    {
        using var fixture = new SourceFixture(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var candidates = await fixture.Deezer.SearchAsync(DeezerQuery, CancellationToken.None);
        Assert.Empty(candidates);
    }

    private static CoverSearchQuery QueryFor(CoverSourceName source)
        => source == CoverSourceName.Deezer ? DeezerQuery : Query;

    private sealed class SourceFixture : IDisposable
    {
        public string Root { get; } = Path.Join(Path.GetTempPath(), "cover-source-caller-" + Guid.NewGuid().ToString("N"));

        public CoverSourceHttpService Http { get; }

        public ItunesCoverSource Itunes { get; }

        public DeezerCoverSource Deezer { get; }

        private PlatformAuthService Auth { get; }

        private IConfiguration Configuration { get; }

        public SourceFixture(Func<HttpRequestMessage, HttpResponseMessage> respond)
        {
            var factory = new StubFactory(respond);
            var environment = new TempEnvironment(Root);
            Http = new CoverSourceHttpService(
                factory, environment, NullLogger<CoverSourceHttpService>.Instance);
            Configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Lastfm:ApiKey"] = "test-key" })
                .Build();
            Auth = new PlatformAuthService(
                environment,
                NullLogger<PlatformAuthService>.Instance,
                DataProtectionProvider.Create(new DirectoryInfo(Path.Join(Root, "keys"))));
            Itunes = new ItunesCoverSource(Http, NullLogger<ItunesCoverSource>.Instance);
            Deezer = new DeezerCoverSource(Http, NullLogger<DeezerCoverSource>.Instance);
        }

        public ICoverSource Create(CoverSourceName source) => source switch
        {
            CoverSourceName.CoverArtArchive => new CoverArtArchiveCoverSource(Http, NullLogger<CoverArtArchiveCoverSource>.Instance),
            CoverSourceName.Deezer => Deezer,
            CoverSourceName.Discogs => new DiscogsCoverSource(Http, Auth, NullLogger<DiscogsCoverSource>.Instance),
            CoverSourceName.Itunes => Itunes,
            CoverSourceName.LastFm => new LastFmCoverSource(Http, Configuration, Auth, NullLogger<LastFmCoverSource>.Instance),
            _ => throw new ArgumentOutOfRangeException(nameof(source))
        };

        public void Dispose()
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
    }

    private sealed class StubFactory(Func<HttpRequestMessage, HttpResponseMessage> respond) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new HttpClient(new StubHandler(respond), disposeHandler: false);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(respond(request));
        }
    }

    private sealed class TempEnvironment : IWebHostEnvironment, IAppDataRootOverride
    {
        private readonly string _root;

        public TempEnvironment(string root)
        {
            _root = root;
            WebRootPath = root;
            ContentRootPath = root;
        }

        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "DeezSpoTag.Tests";
        public string WebRootPath { get; set; }
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; }
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string? AppDataRoot => _root;
    }
}
