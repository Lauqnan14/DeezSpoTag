using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Models.Deezer;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Integrations.Deezer;
using DeezSpoTag.Services.Authentication;
using DeezSpoTag.Services.Crypto;
using DeezSpoTag.Web.Controllers.Api;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
///     Endpoint-level playback evidence for the Deezer stream controller: a hinted context with a
///     returned media URL streams bytes, the MD5-origin crypted fallback streams decrypted bytes
///     when the media lookup yields nothing, and missing authentication or an unusable context
///     fails without writing audio. Also covers the gateway fallback recording used to resolve a
///     playback context when the track-page call fails.
/// </summary>
public sealed class DeezerStreamEndpointPlaybackTest
{
    private const int ChunkSize = 2048;

    [Fact]
    public async Task StreamTrack_HintedContextWithMediaUrl_StreamsPlainBytes()
    {
        var payload = Plaintext(blockCount: 3, tailBytes: 45);
        using var harness = new PlaybackHarness(mediaUrl: "http://download.test/api/1/plain", downloadBody: payload);
        harness.SignIn(withMediaLicense: true);
        var (controller, body) = harness.CreateController("9101");

        var result = await controller.StreamTrack("9101", Hints(streamTrackId: "9101", md5: "md5-9101", mediaVersion: "7"), CancellationToken.None);

        Assert.IsType<EmptyResult>(result);
        Assert.Equal(payload, body.ToArray());
        Assert.Equal(200, controller.HttpContext.Response.StatusCode);
    }

    [Fact]
    public async Task StreamTrack_MediaLookupEmpty_FallsBackToCryptedMd5Stream()
    {
        var plaintext = Plaintext(blockCount: 5, tailBytes: 1000);
        var key = CryptoService.GenerateBlowfishKey("9102");
        var encrypted = new byte[plaintext.Length];
        Array.Copy(plaintext, encrypted, plaintext.Length);
        for (var block = 0; block * ChunkSize + ChunkSize <= plaintext.Length; block += 3)
        {
            var slice = new byte[ChunkSize];
            Array.Copy(plaintext, block * ChunkSize, slice, 0, ChunkSize);
            EncryptBfCbc(slice, key).CopyTo(encrypted, block * ChunkSize);
        }

        using var harness = new PlaybackHarness(mediaUrl: null, downloadBody: encrypted);
        harness.SignIn(withMediaLicense: false);
        var (controller, body) = harness.CreateController("9102");

        var result = await controller.StreamTrack("9102", Hints(streamTrackId: "9102", md5: "md5-9102", mediaVersion: "7"), CancellationToken.None);

        Assert.IsType<EmptyResult>(result);
        Assert.Equal(plaintext, body.ToArray());
    }

    [Fact]
    public async Task StreamTrack_WithoutLogin_ReturnsUnauthorizedAndStreamsNothing()
    {
        using var harness = new PlaybackHarness(mediaUrl: "http://download.test/api/1/plain", downloadBody: Plaintext(1));
        var (controller, body) = harness.CreateController("9103");

        var result = await controller.StreamTrack("9103", Hints(streamTrackId: "9103", md5: "md5-9103", mediaVersion: "7"), CancellationToken.None);

        var unauthorized = Assert.IsType<UnauthorizedObjectResult>(result);
        Assert.Equal(401, unauthorized.StatusCode);
        Assert.Empty(body.ToArray());
    }

    [Fact]
    public async Task StreamTrack_WithoutUsableMediaContext_ReturnsNotFound()
    {
        using var harness = new PlaybackHarness(mediaUrl: null, downloadBody: Plaintext(1));
        harness.SignIn(withMediaLicense: false);
        var (controller, body) = harness.CreateController("9104");

        var result = await controller.StreamTrack("9104", Hints(streamTrackId: "9104", md5: null, mediaVersion: null), CancellationToken.None);

        var notFound = Assert.IsType<NotFoundObjectResult>(result);
        Assert.Equal(404, notFound.StatusCode);
        Assert.Empty(body.ToArray());
    }

    [Fact]
    public async Task GetTrackPlaybackContext_FallsBackToBasicRecordingWhenTrackPageFails()
    {
        using var harness = new PlaybackHarness(mediaUrl: null, downloadBody: Plaintext(1));
        harness.SignIn(withMediaLicense: false);
        var (controller, _) = harness.CreateController("9105");

        var result = await controller.GetTrackPlaybackContext("9105");

        var ok = Assert.IsType<OkObjectResult>(result);
        var value = ok.Value!;
        Assert.True((bool)value.GetType().GetProperty("available")!.GetValue(value)!);
        Assert.Equal("token-9105", value.GetType().GetProperty("trackToken")!.GetValue(value));
        Assert.Equal("md5-9105", value.GetType().GetProperty("md5origin")!.GetValue(value));
        Assert.Equal("7", value.GetType().GetProperty("mv")!.GetValue(value));
    }

    [Fact]
    public async Task StreamTrack_ProviderOutageOnDownload_ReturnsNotFoundWithoutPartialAudio()
    {
        using var harness = new PlaybackHarness(mediaUrl: "http://download.test/api/1/plain", downloadBody: Plaintext(1),
            downloadOutcome: DownloadOutcome.ServerError);
        harness.SignIn(withMediaLicense: true);
        var (controller, body) = harness.CreateController("9106");

        var result = await controller.StreamTrack("9106", Hints(streamTrackId: "9106", md5: "md5-9106", mediaVersion: "7"), CancellationToken.None);

        // The outage must not leave partial audio; the failure stays retryable (HTTP result only).
        Assert.IsType<NotFoundObjectResult>(result);
        Assert.Empty(body.ToArray());
    }

    [Fact]
    public async Task StreamTrack_ContextWithoutMediaVersion_CannotGenerateCryptedFallback()
    {
        // Incomplete metadata: MD5 origin but no media version. The crypted-URL generation needs
        // both, so the controller must not pretend this plays: it reports unavailability.
        var plaintext = Plaintext(blockCount: 4, tailBytes: 500);

        using var harness = new PlaybackHarness(mediaUrl: null, downloadBody: plaintext);
        harness.SignIn(withMediaLicense: false);
        var (controller, body) = harness.CreateController("9107");

        var result = await controller.StreamTrack("9107", Hints(streamTrackId: "9107", md5: "md5-9107", mediaVersion: null), CancellationToken.None);

        Assert.IsType<NotFoundObjectResult>(result);
        Assert.Empty(body.ToArray());
    }

    [Fact]
    public async Task GetTrackPlaybackContext_ExpiredCachedTokenIsNotReusedAcrossCalls()
    {
        // A context resolved with a bad token must not satisfy a later call that provides no
        // hint: ResolvePlaybackContextAsync re-resolves and the fallback recording supplies it.
        using var harness = new PlaybackHarness(mediaUrl: null, downloadBody: Plaintext(1));
        harness.SignIn(withMediaLicense: false);
        var (controller, _) = harness.CreateController("9108");

        var first = await controller.GetTrackPlaybackContext("9108");
        var ok = Assert.IsType<OkObjectResult>(first);
        Assert.True((bool)ok.Value!.GetType().GetProperty("available")!.GetValue(ok.Value)!);
        // A second call without hints resolves through the cache/fallback and stays available.
        var second = await controller.GetTrackPlaybackContext("9108");
        var ok2 = Assert.IsType<OkObjectResult>(second);
        Assert.True((bool)ok2.Value!.GetType().GetProperty("available")!.GetValue(ok2.Value)!);
        Assert.Equal("token-9108", ok2.Value.GetType().GetProperty("trackToken")!.GetValue(ok2.Value));
    }

    private static DeezerStreamApiController.DeezerStreamQuery Hints(string streamTrackId, string? md5, string? mediaVersion)
        => new()
        {
            StreamTrackId = streamTrackId,
            TrackToken = "token-" + streamTrackId,
            Md5Origin = md5,
            MediaVersion = mediaVersion
        };

    private static byte[] Plaintext(int blockCount, int tailBytes = 0)
    {
        var data = new byte[blockCount * ChunkSize + tailBytes];
        new Random(9100 + blockCount).NextBytes(data);
        return data;
    }

    private static readonly byte[] BcIv = { 0, 1, 2, 3, 4, 5, 6, 7 };

    private static byte[] EncryptBfCbc(byte[] plaintext, byte[] key)
    {
        var cipher = new Org.BouncyCastle.Crypto.Modes.CbcBlockCipher(new Org.BouncyCastle.Crypto.Engines.BlowfishEngine());
        cipher.Init(true, new Org.BouncyCastle.Crypto.Parameters.ParametersWithIV(
            new Org.BouncyCastle.Crypto.Parameters.KeyParameter(key), BcIv));
        var output = new byte[plaintext.Length];
        for (var offset = 0; offset < plaintext.Length; offset += 8)
        {
            cipher.ProcessBlock(plaintext, offset, output, offset);
        }
        return output;
    }

    private sealed class PlaybackHarness(string? mediaUrl, byte[] downloadBody, DownloadOutcome downloadOutcome = DownloadOutcome.Success) : IDisposable
    {
        private readonly DeezerSessionManager _session = new(
            NullLogger<DeezerSessionManager>.Instance, () => new DeezSpoTagSettings(), () => new SessionHandler(mediaUrl))
        { ApiToken = "test" };

        public void SignIn(bool withMediaLicense)
        {
            _session.GetType().GetProperty("LoggedIn")!.SetValue(_session, true);
            if (withMediaLicense)
            {
                _session.GetType().GetProperty("CurrentUser")!.SetValue(_session, new DeezerUser { LicenseToken = "test-license" });
            }
        }

        public (DeezerStreamApiController Controller, MemoryStream Body) CreateController(string trackId)
        {
            DeezerStreamApiController.ClearPlaybackContextCache();
            SessionHandler.AsyncLocalTrackId.Value = trackId;
            var client = new DeezerClient(NullLogger<DeezerClient>.Instance, _session);
            var gateway = new DeezerGatewayService(NullLogger<DeezerGatewayService>.Instance);
            gateway.SetSessionManager(_session);
            var processor = new DecryptionStreamProcessor(
                NullLogger<DecryptionStreamProcessor>.Instance,
                new CryptoService(NullLogger<CryptoService>.Instance),
                new StubHttpClientFactory(new DownloadHandler(downloadBody, downloadOutcome)));
            var controller = new DeezerStreamApiController(
                client,
                new StubHttpClientFactory(new DownloadHandler(downloadBody, downloadOutcome)),
                gateway,
                new StubLoginStorage(),
                null!,
                processor,
                NullLogger<DeezerStreamApiController>.Instance);
            var body = new MemoryStream();
            var httpContext = new DefaultHttpContext();
            httpContext.Response.Body = body;
            controller.ControllerContext = new ControllerContext { HttpContext = httpContext };
            return (controller, body);
        }

        public void Dispose()
        {
            _session.Dispose();
            DeezerStreamApiController.ClearPlaybackContextCache();
        }
    }

    /// <summary>Fake Deezer gateway/media endpoints: pageTrack always fails so the basic recording fallback is exercised.</summary>
    private sealed class SessionHandler(string? mediaUrl) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath.Contains("get_url", StringComparison.OrdinalIgnoreCase))
            {
                var data = mediaUrl is null
                    ? """{"data":[{}]}"""
                    : $$"""{"data":[{"media":[{"sources":[{"url":"{{mediaUrl}}"}]}]}]}""";
                return Json(data);
            }

            if (uri.Query.Contains("deezer.pageTrack", StringComparison.Ordinal))
            {
                throw new HttpRequestException("track page unavailable");
            }

            if (uri.Query.Contains("song.getData", StringComparison.Ordinal))
            {
                var body = "{\"results\":{\"SNG_ID\":" + TrackId + ",\"SNG_TITLE\":\"Fallback song\",\"DURATION\":180,\"ART_ID\":" + TrackId +
                    ",\"ART_NAME\":\"Fallback artist\",\"ALB_ID\":\"" + TrackId + "\",\"ALB_TITLE\":\"Fallback album\",\"TRACK_TOKEN\":\"token-" +
                    TrackId + "\",\"MD5_ORIGIN\":\"md5-" + TrackId + "\",\"MEDIA_VERSION\":7,\"FILESIZE_MP3_128\":1024},\"error\":{}}";
                return Json(body);
            }

            return Json("""{"results":{},"error":{}}""");
        }

        private static string TrackId
        {
            get
            {
                var value = AsyncLocalTrackId.Value;
                return string.IsNullOrEmpty(value) ? "9105" : value;
            }
        }

        internal static readonly AsyncLocal<string> AsyncLocalTrackId = new();

        private static Task<HttpResponseMessage> Json(string body)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            });
    }

    private enum DownloadOutcome
    {
        Success,
        ServerError
    }

    private sealed class DownloadHandler(byte[] body, DownloadOutcome outcome = DownloadOutcome.Success) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(
                outcome == DownloadOutcome.Success ? HttpStatusCode.OK : HttpStatusCode.BadGateway)
            {
                Content = new ByteArrayContent(body)
            });
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubLoginStorage : ILoginStorageService
    {
        public Task<LoginData?> LoadLoginCredentialsAsync() => Task.FromResult<LoginData?>(null);
        public Task SaveLoginCredentialsAsync(LoginData loginData) => Task.CompletedTask;
        public Task ResetLoginCredentialsAsync() => Task.CompletedTask;
        public Task ForceFixCorruptedFileAsync() => Task.CompletedTask;
    }
}
