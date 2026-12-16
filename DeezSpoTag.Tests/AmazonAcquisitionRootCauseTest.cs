using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Download.Amazon;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Shared.Utils;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Task 6 control evidence. A known-good acquisition and Fatuma's contract-less 404 are driven
/// through the SAME route, client, signed session and quality context. Only the controlled
/// provider response changes. This distinguishes request construction from the response
/// boundary without claiming a live upstream success that was never authorized.
/// </summary>
[Collection("Settings Config Isolation")]
public sealed class AmazonAcquisitionRootCauseTest
{
    private const string Asin = "B09B93HVG2";
    private const string AppVersion = "amzn@2.3.12";

    [Fact]
    public async Task KnownGoodControlAndFatuma404_AreIdenticalRequests_DifferOnlyInResponse()
    {
        var root = Path.Join(Path.GetTempPath(), "amazon-root-cause-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            var audio = await CreateFlacFixtureAsync(root);
            var (service, handler, registry) = BuildService(root);

            handler.FailDownload = false;
            var goodPath = await service.DownloadAsync(Request("HD_FLAC", Path.Join(root, "control")), false, null, null, CancellationToken.None);
            Assert.True(File.Exists(goodPath));
            var control = handler.Requests
                .Where(static request => request.Path.EndsWith("/tickets", StringComparison.Ordinal)
                    || request.Path.EndsWith("/amazeamazeamaze", StringComparison.Ordinal))
                .Select(static request => request with { Nonce = "", Signature = "", Timestamp = "" }).ToList();

            handler.Reset();
            handler.FailDownload = true;
            var failure = await Assert.ThrowsAsync<HttpRequestException>(() =>
                service.DownloadAsync(Request("HD_FLAC", Path.Join(root, "failure")), false, null, null, CancellationToken.None));
            var failing = handler.Requests
                .Where(static request => request.Path.EndsWith("/tickets", StringComparison.Ordinal)
                    || request.Path.EndsWith("/amazeamazeamaze", StringComparison.Ordinal))
                .Select(static request => request with { Nonce = "", Signature = "", Timestamp = "" }).ToList();

            Assert.Equal(HttpStatusCode.NotFound, failure.StatusCode);
            Assert.Equal(control.Count, failing.Count);
            for (var index = 0; index < control.Count; index++)
            {
                Assert.Equal(control[index].Path, failing[index].Path);
                Assert.Equal(control[index].Body, failing[index].Body);
                Assert.Equal(control[index].StableHeaders, failing[index].StableHeaders);
            }

            var ticket = Assert.Single(failing.Where(request => request.Path.EndsWith("/tickets", StringComparison.Ordinal)));
            var expectedHash = Convert.ToHexString(SHA256.HashData(
                Encoding.UTF8.GetBytes($"amazeamazeamaze:track:{Asin.ToLowerInvariant()}"))).ToLowerInvariant();
            Assert.Contains("\"capability\":\"download_ticket\"", ticket.Body);
            Assert.Contains("\"provider\":\"amazeamazeamaze\"", ticket.Body);
            Assert.Contains($"\"resource_hash\":\"{expectedHash}\"", ticket.Body);

            var download = Assert.Single(failing.Where(request => request.Path.EndsWith("/amazeamazeamaze", StringComparison.Ordinal)));
            Assert.Equal("""{"asin":"B09B93HVG2","codec":"flac"}""", download.Body);
            Assert.Equal(AppVersion, download.StableHeaders["X-Zarz-App-Version"]);
            Assert.Equal("extension", download.StableHeaders["X-Zarz-Platform"]);
            Assert.Equal("SpotiFLAC-Mobile/amzn@2.3.12", download.StableHeaders["User-Agent"]);
            Assert.True(download.StableHeaders.ContainsKey("X-Zarz-Ticket"));
            var rawDownload = Assert.Single(handler.Requests.Where(
                request => request.Path.EndsWith("/amazeamazeamaze", StringComparison.Ordinal)));
            Assert.True(rawDownload.Nonce.Length > 0);
            Assert.True(rawDownload.Signature.Length > 0);

            // Both saved FLAC qualities resolve to the same wire codec, so the second ladder
            // step is not a distinct request contract that could explain the 404.
            var codecMethod = typeof(AmazonDownloadService).GetMethod("ResolveAmazonCodec", BindingFlags.NonPublic | BindingFlags.Static)!;
            Assert.Equal("flac", codecMethod.Invoke(null, ["ULTRA_HD_FLAC"]));
            Assert.Equal("flac", codecMethod.Invoke(null, ["HD_FLAC"]));
            Assert.Equal(FallbackFailureClassifier.ProviderTransient, FallbackFailureClassifier.Classify(failure));
            Assert.Null(FallbackFailureClassifier.GetRetryAfterUtc(failure));
            // The bare 404 is recording evidence for this ASIN: no provider-health failure
            // was recorded for either the control or the failing run.
            Assert.Equal(0, registry.FailureCalls);
            Assert.False(FallbackFailureClassifier.IsConclusiveAbsenceClass(failure.StatusCode == HttpStatusCode.NotFound
                ? FallbackFailureClassifier.ProviderTransient : null));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Generic404RecoversValidatedDifferentAsinAndRetriesOnce()
    {
        var root = Path.Join(Path.GetTempPath(), "amazon-recovery-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            await CreateFlacFixtureAsync(root);
            var (service, handler, registry) = BuildService(root);
            handler.RecoverAfterFirst404 = true;
            var resolver = new CanonicalResolver();
            typeof(AmazonDownloadService).GetField("_catalogResolver", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(service, resolver);

            // URL-only provenance (no saved ID on the request): canonical recovery remains.
            var path = await service.DownloadAsync(
                Request("HD_FLAC", Path.Join(root, "recovered"), includeSavedId: false), false, null, null, CancellationToken.None);

            Assert.True(File.Exists(path));
            var downloads = handler.Requests
                .Where(request => request.Path.EndsWith("/amazeamazeamaze", StringComparison.Ordinal)).ToList();
            Assert.Equal(2, downloads.Count);
            Assert.Contains(Asin, downloads[0].Body);
            Assert.Contains("B0DF9F8WJ6", downloads[1].Body);
            Assert.Equal(1, resolver.Calls);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SavedAsin404IsNotReplacedByCanonicalRecovery()
    {
        var root = Path.Join(Path.GetTempPath(), "amazon-saved-asin-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            await CreateFlacFixtureAsync(root);
            var (service, handler, registry) = BuildService(root);
            handler.RecoverAfterFirst404 = true;
            var resolver = new CanonicalResolver();
            typeof(AmazonDownloadService).GetField("_catalogResolver", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(service, resolver);

            // The ASIN on this request is the saved matrix identity: its 404 is reported
            // for that ID and must never trigger a replacement-ASIN catalog lookup.
            var failure = await Assert.ThrowsAsync<HttpRequestException>(() =>
                service.DownloadAsync(Request("HD_FLAC", Path.Join(root, "saved")), false, null, null, CancellationToken.None));

            Assert.Equal(HttpStatusCode.NotFound, failure.StatusCode);
            Assert.Equal(0, resolver.Calls);
            Assert.Equal(0, registry.FailureCalls);
            var downloads = handler.Requests
                .Where(request => request.Path.EndsWith("/amazeamazeamaze", StringComparison.Ordinal)).ToList();
            Assert.Single(downloads);
            Assert.Contains(Asin, downloads[0].Body);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SavedAmazonIdWinsOverDifferingServiceUrl()
    {
        var root = Path.Join(Path.GetTempPath(), "amazon-saved-wins-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            await CreateFlacFixtureAsync(root);
            var (service, handler, registry) = BuildService(root);
            var request = Request("HD_FLAC", Path.Join(root, "saved-wins"));
            request.ServiceUrl = "https://music.amazon.com/tracks/B0ZZZZZZZZ";

            var path = await service.DownloadAsync(request, false, null, null, CancellationToken.None);

            Assert.True(File.Exists(path));
            var downloads = handler.Requests
                .Where(request => request.Path.EndsWith("/amazeamazeamaze", StringComparison.Ordinal)).ToList();
            Assert.Single(downloads);
            Assert.Contains(Asin, downloads[0].Body);
            Assert.DoesNotContain("B0ZZZZZZZZ", downloads[0].Body, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task MalformedSuccessResponseIsAnOperationalFailureNotCatalogueAbsence()
    {
        var root = Path.Join(Path.GetTempPath(), "amazon-malformed-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            var (service, handler, registry) = BuildService(root);
            handler.MalformedDownloadBody = true;
            var failure = await Assert.ThrowsAnyAsync<Exception>(() =>
                service.DownloadAsync(Request("HD_FLAC", root), false, null, null, CancellationToken.None));
            var errorClass = FallbackFailureClassifier.Classify(failure);

            Assert.False(FallbackFailureClassifier.IsConclusiveAbsenceClass(errorClass));
            Assert.False(FallbackFailureClassifier.IsPlanUnavailable(
                [new("step-0", "amazon", "HD_FLAC", [], "direct_url")],
                [new("step-0", "failed", errorClass, failure.Message)],
                null, 0));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task CoolingProvider_IsDeferredBeforeAnyRequest()
    {
        var root = Path.Join(Path.GetTempPath(), "amazon-cooldown-" + Path.GetRandomFileName());
        Directory.CreateDirectory(root);
        try
        {
            var retryAt = DateTimeOffset.UtcNow.AddMinutes(4);
            var (service, handler, registry) = BuildService(root, new Registry { CooldownUntil = retryAt });

            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.DownloadAsync(Request("HD_FLAC", root), false, null, null, CancellationToken.None));

            Assert.Contains("cooling down", failure.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(retryAt, FallbackFailureClassifier.GetRetryAfterUtc(failure));
            Assert.Equal(retryAt, FallbackFailureClassifier.GetDeferredUntilUtc(failure));
            Assert.Empty(handler.Requests);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ExplicitQualityRejectionIsStepScopedAndConclusiveOnlyForThatStep()
    {
        var failure = new HttpRequestException(
            """{"error":{"code":"QUALITY_UNAVAILABLE","retryable":false,"retry_mode":"none"}}""",
            null, HttpStatusCode.NotFound);
        FallbackFailureClassifier.AttachProviderErrorContract(failure,
            """{"code":"QUALITY_UNAVAILABLE","origin":"provider","retryable":false,"retry_mode":"none"}""");

        var errorClass = FallbackFailureClassifier.Classify(failure);
        Assert.Equal(FallbackFailureClassifier.QualityBelowRequested, errorClass);
        Assert.True(FallbackFailureClassifier.IsConclusiveAbsenceClass(errorClass));
        Assert.False(FallbackFailureClassifier.IsPlanUnavailable(
            [
                new("step-0", "amazon", "ULTRA_HD_FLAC", [], "direct_url"),
                new("step-1", "amazon", "HD_FLAC", [], "direct_url")
            ],
            [new("step-0", "failed", errorClass, "quality rejected", 0)],
            null, 0));
    }

    private static AmazonDownloadRequest Request(string quality, string root, bool includeSavedId = true) => new()
    {
        AmazonId = includeSavedId ? Asin : string.Empty,
        ServiceUrl = includeSavedId ? string.Empty : $"https://music.amazon.com/tracks/{Asin}",
        TrackName = "Fatuma", ArtistName = "Ethic Entertainment",
        AlbumName = "Album", DurationSeconds = 1, Quality = quality,
        OutputDir = Path.Join(root, "downloads"), FilenameFormat = "{artist} - {title}"
    };

    private static (AmazonDownloadService Service, RecordingHandler Handler, Registry Registry) BuildService(string root, Registry? registry = null)
    {
        var sessions = new ZarzSignedSessionCoordinator(NullLogger<ZarzSignedSessionCoordinator>.Instance);
        sessions.RegisterScopeAsync(
            new PublicApiDefinitionCatalog().Get("amazon").ToZarzOptions(), CancellationToken.None).GetAwaiter().GetResult();
        sessions.EnsureSessionAsync("amazon", (_, _) => Task.FromResult(
            new ZarzSessionBootstrapResult(
                new ZarzSignedSession
                {
                    InstallId = "control-install", SessionId = "control-session",
                    SessionSecret = "control-secret", ExpiresAt = DateTimeOffset.UtcNow.AddDays(2)
                }, null)), CancellationToken.None).GetAwaiter().GetResult();
        var handler = new RecordingHandler(root);
        var client = new HttpClient(handler);
        var effectiveRegistry = registry ?? new Registry();
        var service = new AmazonDownloadService(
            NullLogger<AmazonDownloadService>.Instance, effectiveRegistry, sessions);
        typeof(AmazonDownloadService).GetField("_client", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(service, client);
        return (service, handler, effectiveRegistry);
    }

    private static async Task<byte[]> CreateFlacFixtureAsync(string root)
    {
        var fixture = Path.Join(root, "fixture.flac");
        var start = new System.Diagnostics.ProcessStartInfo("ffmpeg")
        {
            RedirectStandardError = true, UseShellExecute = false
        };
        foreach (var argument in new[]
        {
            "-v", "error", "-f", "lavfi", "-i", "anullsrc=r=44100:cl=stereo", "-t", "1", "-c:a", "flac", "-y", fixture
        })
        {
            start.ArgumentList.Add(argument);
        }
        using var process = System.Diagnostics.Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, await errors);
        return await File.ReadAllBytesAsync(fixture);
    }

    internal sealed record WireRequest(
        string Path,
        string Body,
        IReadOnlyDictionary<string, string> StableHeaders,
        string Nonce,
        string Signature,
        string Timestamp);

    private sealed class RecordingHandler(string root) : HttpMessageHandler
    {
        private byte[]? _audio;
        private bool _recovered;
        public bool FailDownload { get; set; }
        public bool MalformedDownloadBody { get; set; }
        public bool RecoverAfterFirst404 { get; set; }
        public List<WireRequest> Requests { get; } = [];

        public void Reset() => Requests.Clear();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            var stableHeaders = request.Headers
                .Where(header => header.Key is not ("X-Zarz-Nonce" or "X-Zarz-Signature" or "X-Zarz-Timestamp"))
                .ToDictionary(header => header.Key, header => string.Join(",", header.Value), StringComparer.OrdinalIgnoreCase);
            Requests.Add(new WireRequest(
                request.RequestUri!.AbsolutePath, body, stableHeaders,
                Header(request, "X-Zarz-Nonce"), Header(request, "X-Zarz-Signature"), Header(request, "X-Zarz-Timestamp")));

            if (request.RequestUri.AbsolutePath.EndsWith("/tickets", StringComparison.Ordinal))
            {
                return new(HttpStatusCode.OK) { Content = new StringContent("""{"ticket":"control-ticket"}""") };
            }
            if (request.RequestUri.AbsolutePath.EndsWith("/amazeamazeamaze", StringComparison.Ordinal))
            {
                if (RecoverAfterFirst404 && !_recovered && body.Contains(Asin, StringComparison.Ordinal))
                {
                    _recovered = true;
                    return new(HttpStatusCode.NotFound)
                    {
                        Content = new StringContent("""{"error":"Upstream request failed"}""")
                    };
                }
                if (FailDownload)
                {
                    return new(HttpStatusCode.NotFound)
                    {
                        Content = new StringContent("""{"error":"Upstream request failed"}""")
                    };
                }
                return new(HttpStatusCode.OK)
                {
                    Content = new StringContent(MalformedDownloadBody
                        ? "not-json"
                        : """{"audio":{"url":"https://audio.invalid/control.flac","codec":"flac"}}""")
                };
            }
            if (request.RequestUri.Host == "audio.invalid")
            {
                _audio ??= File.ReadAllBytes(Path.Join(root, "fixture.flac"));
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(_audio) };
            }
            throw new InvalidOperationException("Unexpected request: " + request.RequestUri);
        }

        private static string Header(HttpRequestMessage request, string name)
            => request.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : string.Empty;
    }

    private sealed class CanonicalResolver : IAmazonFallbackTrackResolver
    {
        public int Calls;

        public Task<AmazonFallbackTrackResolution?> ResolveAmazonCanonicalTrackAsync(
            string amazonId, string title, string artist, string? album, int? durationMs,
            string? isrc, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult<AmazonFallbackTrackResolution?>(
                string.Equals(amazonId, Asin, StringComparison.OrdinalIgnoreCase)
                    ? new("B0DF9F8WJ6", "https://music.amazon.com/tracks/B0DF9F8WJ6")
                    : null);
        }

        public Task<AmazonFallbackTrackResolution?> ResolveAmazonFallbackTrackAsync(
            string title, string artist, string? album, int? durationMs, string? isrc,
            CancellationToken cancellationToken)
            => Task.FromResult<AmazonFallbackTrackResolution?>(null);

        public Task<AmazonFallbackTrackResolution?> ResolveAmazonAtmosFallbackTrackAsync(
            string title, string artist, string? album, int? durationMs, string? isrc,
            string? amazonId, CancellationToken cancellationToken)
            => Task.FromResult<AmazonFallbackTrackResolution?>(null);
    }

    private sealed class Registry : DeezSpoTag.Integrations.Amazon.IAmazonPublicProviderRegistry
    {
        public DateTimeOffset? CooldownUntil { get; init; }
        public int FailureCalls;

        public Task<IReadOnlyList<DeezSpoTag.Integrations.Amazon.AmazonPublicProvider>> GetProvidersAsync(CancellationToken ct)
            => Task.FromResult<IReadOnlyList<DeezSpoTag.Integrations.Amazon.AmazonPublicProvider>>(
                [new("fixture", "fixture", "download", "", null, null, true, "ready", null, null, null, null, null, CooldownUntil)]);

        public Task<bool> IsCoolingDownAsync(string id, CancellationToken ct)
            => Task.FromResult(CooldownUntil > DateTimeOffset.UtcNow);
        public Task<IReadOnlyList<DeezSpoTag.Integrations.Amazon.AmazonPublicProvider>> CheckEnabledProvidersAsync(CancellationToken ct) => GetProvidersAsync(ct);
        public Task<DeezSpoTag.Integrations.Amazon.AmazonPublicProvider?> SetEnabledAsync(string id, bool enabled, CancellationToken ct) => throw new NotSupportedException();
        public Task RecordSuccessAsync(string id, long ms, CancellationToken ct) => Task.CompletedTask;
        public Task RecordFailureAsync(string id, string category, long ms, CancellationToken ct)
        {
            FailureCalls++;
            return Task.CompletedTask;
        }
    }
}
