using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeezSpoTag.Integrations.Deezer;
using DeezSpoTag.Services.Crypto;
using DeezSpoTag.Services.Download.Deezer;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

[Collection("Settings Config Isolation")]
public sealed class DeezerPublicDownloadServiceTest
{
    private const int ChunkSize = 2048;

    [Theory]
    [InlineData("""{"success":true,"download_url":"https://cdn.example/a","direct_download_url":"https://cdn.example/b","direct_downloadable":true,"deezer_track_id":"777"}""", "https://cdn.example/b", false, "777")]
    [InlineData("""{"success":true,"download_url":"https://cdn.example/a","direct_download_url":"https://cdn.example/b","direct_downloadable":false}""", "https://cdn.example/a", true, "1234")]
    [InlineData("""{"success":true,"direct_download_url":"https://cdn.example/b","direct_downloadable":true,"requires_client_decryption":true}""", "https://cdn.example/b", true, "1234")]
    [InlineData("""{"success":true,"download_url":"https://cdn.example/a","deezer_encrypted":true}""", "https://cdn.example/a", true, "1234")]
    [InlineData("""{"success":true,"download_url":"https://cdn.example/a"}""", "https://cdn.example/a", false, "1234")]
    public void ParseDescriptor_AppliesMornyePrecedence(string body, string expectedUrl, bool expectedDecrypt, string expectedMediaId)
    {
        var descriptor = DeezerPublicDownloadService.ParseDescriptor(body, "1234");
        Assert.Equal(expectedUrl, descriptor.Url);
        Assert.Equal(expectedDecrypt, descriptor.RequiresDecryption);
        Assert.Equal(expectedMediaId, descriptor.MediaTrackId);
    }

    [Fact]
    public void ParseDescriptor_ExtractsMediaSongIdFromCdnUrl()
    {
        var descriptor = DeezerPublicDownloadService.ParseDescriptor(
            """{"success":true,"download_url":"https://e-cdn-proxy-1.dzcdn.net/media/1/2/3/4567/abcdef0123456789.flac?period=1","deezer_encrypted":true}""",
            "1234");
        Assert.True(descriptor.RequiresDecryption);
        Assert.Equal("4567", descriptor.MediaTrackId);
    }

    [Fact]
    public void ParseDescriptor_FailureEnvelopeThrowsWithMessage()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            DeezerPublicDownloadService.ParseDescriptor("""{"success":false,"message":"nope"}""", "1234"));
        Assert.Equal("nope", ex.Message);
    }

    [Theory]
    [InlineData("""{"download_url":"https://cdn.example/a"}""")]
    [InlineData("""{"success":"true","download_url":"https://cdn.example/a"}""")]
    [InlineData("""{"success":true,"download_url":"/relative/audio"}""")]
    public void ParseDescriptor_RejectsUnsuccessfulOrUnusableDescriptor(string body)
        => Assert.Throws<InvalidOperationException>(() => DeezerPublicDownloadService.ParseDescriptor(body, "1234"));

    [Theory]
    [InlineData("\"deezer:4567\"")]
    [InlineData("\"https://www.deezer.com/track/4567\"")]
    [InlineData("4567")]
    public void ParseDescriptor_NormalizesMediaTrackId(string mediaId)
    {
        var descriptor = DeezerPublicDownloadService.ParseDescriptor(
            $$"""{"success":true,"download_url":"https://cdn.example/a","deezer_track_id":{{mediaId}}}""", "1234");
        Assert.Equal("4567", descriptor.MediaTrackId);
    }

    [Fact]
    public void ClassifyProviderFailure_ProviderUnavailable_HonoursAdvertisedRetryAfter()
    {
        // Restored classification: only a native advertised retry instant attached to the
        // failure becomes a deferral; the contract's retry_after_seconds alone does not
        // synthesise one (that synthetic cooldown was removed with the restoration).
        const string contractBody = """{"error":"Provider temporarily unavailable","code":"PROVIDER_UNAVAILABLE","origin":"provider","retryable":true,"retry_mode":"same_operation","retry_after_seconds":10}""";
        var now = DateTimeOffset.UtcNow;
        var failure = new HttpRequestException(
            $"Deezer download API failed with HTTP 503: {contractBody}",
            null,
            HttpStatusCode.ServiceUnavailable);
        DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.AttachProviderErrorContract(failure, contractBody);
        DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.AttachProviderRetryAfterUtc(failure, now.AddSeconds(10));

        var decision = ZarzSignedSessionContract.ClassifyProviderFailure(failure, now);

        Assert.Equal("provider_unavailable", decision.HealthCategory);
        Assert.Equal(now.AddSeconds(10), decision.RetryAtUtc);
    }

    [Theory]
    [InlineData("12345")]
    [InlineData("deezer:12345")]
    [InlineData("https://www.deezer.com/en/track/12345")]
    public async Task ResolveDownloadAsync_SendsSignedTicketAndDescriptorRequest(string trackId)
    {
        var root = Path.Combine(Path.GetTempPath(), "dst-dzr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var handler = new RoutingHandler();
            var service = await CreateServiceAsync(handler, new ServiceCollection().BuildServiceProvider());
            var descriptor = await service.ResolveDownloadAsync(trackId, CancellationToken.None);

            Assert.Equal("https://cdn.example/media/1/2/3/4567/abcdef0123456789.flac", descriptor.Url);
            Assert.True(descriptor.RequiresDecryption);
            Assert.Equal("4567", descriptor.MediaTrackId);

            var ticket = Assert.Single(handler.Requests, r => r.Path.EndsWith("/v2/tickets", StringComparison.Ordinal));
            var expectedHash = Convert.ToHexString(SHA256.HashData(
                Encoding.UTF8.GetBytes("dzr:track:https://www.deezer.com/track/12345"))).ToLowerInvariant();
            Assert.Contains("\"provider\":\"dzr\"", ticket.Body);
            Assert.Contains($"\"resource_hash\":\"{expectedHash}\"", ticket.Body);
            Assert.False(string.IsNullOrWhiteSpace(ticket.Headers["X-Zarz-Signature"]));

            var download = Assert.Single(handler.Requests, r => r.Path.EndsWith("/v2/dl/dzr", StringComparison.Ordinal));
            Assert.Equal("ticket-1", download.Headers["X-Zarz-Ticket"]);
            Assert.Equal("""{"id":"12345","type":"track","platform":"deezer","url":"https://www.deezer.com/track/12345"}""", download.Body);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public async Task ResolveDownloadAsync_CooldownPreservesDeadlineWithoutSendingRequest()
    {
        var root = Path.Combine(Path.GetTempPath(), "dst-dzr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            using var provider = new ServiceCollection().BuildServiceProvider();
            var handler = new RoutingHandler();
            var retryAt = DateTimeOffset.UtcNow.AddMinutes(2);
            var service = await CreateServiceAsync(handler, provider, registry: new FakeRegistry(retryAt));

            var failure = await Assert.ThrowsAsync<InvalidOperationException>(
                () => service.ResolveDownloadAsync("12345", CancellationToken.None));
            Assert.Contains("cooling down", failure.Message);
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
    public async Task ResolveDownloadAsync_CoolingDownWithoutDeadline_DoesNotSynthesiseDeferral()
    {
        var root = Path.Combine(Path.GetTempPath(), "dst-dzr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            using var provider = new ServiceCollection().BuildServiceProvider();
            var handler = new RoutingHandler();
            // Registry reports a cooldown but carries no deadline (snapshot/re-read race):
            // restored behaviour attaches no deferral — only an actual persisted deadline
            // becomes one (aligned with Amazon/Qobuz); nothing is synthesised here.
            var service = await CreateServiceAsync(handler, provider, registry: new FakeRegistry(forceCoolingDown: true));

            var failure = await Assert.ThrowsAsync<InvalidOperationException>(
                () => service.ResolveDownloadAsync("12345", CancellationToken.None));
            Assert.Contains("cooling down", failure.Message);
            Assert.Null(FallbackFailureClassifier.GetDeferredUntilUtc(failure));
            Assert.Null(FallbackFailureClassifier.GetRetryAfterUtc(failure));
            Assert.Empty(handler.Requests);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ResolveDownloadAsync_RealProviderFailureCarriesRetryDeadlineAndConsumesAttempt()
    {
        var root = Path.Combine(Path.GetTempPath(), "dst-dzr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            using var provider = new ServiceCollection().BuildServiceProvider();
            var handler = new RoutingHandler { FailDescriptor = true };
            var service = await CreateServiceAsync(handler, provider);

            var before = DateTimeOffset.UtcNow;
            var failure = await Assert.ThrowsAsync<HttpRequestException>(
                () => service.ResolveDownloadAsync("12345", CancellationToken.None));

            Assert.InRange(FallbackFailureClassifier.GetRetryAfterUtc(failure)!.Value,
                before.AddSeconds(9), DateTimeOffset.UtcNow.AddSeconds(11));
            Assert.Null(FallbackFailureClassifier.GetDeferredUntilUtc(failure));
            Assert.Contains(handler.Requests, request => request.Path.EndsWith("/v2/dl/dzr", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ResolveDownloadAsync_ExpiredStoredSession_BootstrapsBeforeTicketAndResolves()
    {
        var root = Path.Combine(Path.GetTempPath(), "dst-dzr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            using var provider = new ServiceCollection().BuildServiceProvider();
            var handler = new RoutingHandler();
            var service = await CreateServiceAsync(handler, provider, sessionRoot: root, seedExpiredSession: true);

            var descriptor = await service.ResolveDownloadAsync("12345", CancellationToken.None);

            Assert.Equal("https://cdn.example/media/1/2/3/4567/abcdef0123456789.flac", descriptor.Url);
            Assert.True(descriptor.RequiresDecryption);
            Assert.Equal("4567", descriptor.MediaTrackId);
            var bootstrapIndex = handler.Requests.FindIndex(r => r.Path.Contains("/bootstrap", StringComparison.Ordinal));
            var ticketIndex = handler.Requests.FindIndex(r => r.Path.EndsWith("/v2/tickets", StringComparison.Ordinal));
            Assert.True(bootstrapIndex >= 0);
            Assert.True(ticketIndex > bootstrapIndex);
            Assert.Single(handler.Requests, r => r.Path.Contains("/bootstrap", StringComparison.Ordinal));
            var stored = JsonSerializer.Deserialize<ZarzSignedSession>(
                await File.ReadAllTextAsync(Path.Join(root, "deezer", "zarz-signed-session.json")));
            Assert.NotNull(stored);
            Assert.Equal("session-reissued", stored!.SessionId);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ResolveDownloadAsync_BootstrapChallenge_FailsVerificationWithoutTryingNextProvider()
    {
        var root = Path.Combine(Path.GetTempPath(), "dst-dzr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            using var provider = new ServiceCollection().BuildServiceProvider();
            var handler = new RoutingHandler { BootstrapChallenge = true };
            var service = await CreateServiceAsync(
                handler, provider,
                registry: new FakeRegistry(providerCount: 2),
                sessionRoot: root, seedExpiredSession: true);

            var failure = await Assert.ThrowsAsync<InvalidOperationException>(
                () => service.ResolveDownloadAsync("12345", CancellationToken.None));

            Assert.Contains("verification is required", failure.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Single(handler.Requests, r => r.Path.Contains("/bootstrap", StringComparison.Ordinal));
            Assert.DoesNotContain(handler.Requests,
                r => r.Path.EndsWith("/v2/dl/dzr", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task IsEligibleAsync_ExpiredStoredSession_ReturnsFalseWithoutGatewayRequests()
    {
        var root = Path.Combine(Path.GetTempPath(), "dst-dzr-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            using var provider = new ServiceCollection().BuildServiceProvider();
            var handler = new RoutingHandler();
            var service = await CreateServiceAsync(handler, provider, sessionRoot: root, seedExpiredSession: true);

            Assert.False(await service.IsEligibleAsync(CancellationToken.None));
            Assert.Empty(handler.Requests);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task AcquireToFileAsync_DecryptsPatternedFixture()
    {
        var root = Path.Combine(Path.GetTempPath(), "dst-dzr-acq-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var scope = new TestConfigRootScope(root);
            var trackId = "4567";
            var plaintext = new byte[ChunkSize * 4];
            new Random(42).NextBytes(plaintext);
            for (var block = 0; block < 4; block++) plaintext[block * ChunkSize] = (byte)('A' + block);
            var key = CryptoService.GenerateBlowfishKey(trackId);
            var encrypted = BuildEncryptedFixture(plaintext, key);

            var services = new ServiceCollection();
            services.AddScoped<DecryptionStreamProcessor>(_ => new DecryptionStreamProcessor(
                NullLogger<DecryptionStreamProcessor>.Instance,
                new CryptoService(NullLogger<CryptoService>.Instance),
                new StubFactory()));
            using var provider = services.BuildServiceProvider();

            var handler = new RoutingHandler { MediaBytes = encrypted };
            var service = await CreateServiceAsync(handler, provider, descriptorTrackId: trackId);
            var outputPath = Path.Combine(root, "song.flac");
            var (path, descriptor) = await service.AcquireToFileAsync(trackId, outputPath, CancellationToken.None);

            Assert.Equal(outputPath, path);
            Assert.True(descriptor.RequiresDecryption);
            Assert.Equal(plaintext, await File.ReadAllBytesAsync(outputPath));
            Assert.False(File.Exists(Path.Combine(root, "song.encrypted.flac")));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best effort */ }
        }
    }

    private static async Task<DeezerPublicDownloadService> CreateServiceAsync(
        RoutingHandler handler,
        IServiceProvider serviceProvider,
        string descriptorTrackId = "4567",
        FakeRegistry? registry = null,
        string? sessionRoot = null,
        bool seedExpiredSession = false)
    {
        var options = new ZarzSessionClientOptions(
            "deezer", "Deezer", "deezer@1.3.5", "https://api.zarz.moe/v2", "/dl/dzr", "dzr",
            ZarzSignedSessionContract.BuildBootstrapQuery,
            ZarzSignedSessionContract.ResolveVerificationUrl,
            ZarzSignedSessionContract.ExchangeGrantAsync,
            ZarzSignedSessionContract.RefreshPath);
        var sessions = new ZarzSignedSessionCoordinator(NullLogger<ZarzSignedSessionCoordinator>.Instance);
        await sessions.RegisterScopeAsync(options, CancellationToken.None);
        await sessions.EnsureSessionAsync("deezer", (_, _) => Task.FromResult(
            new ZarzSessionBootstrapResult(
                new ZarzSignedSession
                {
                    InstallId = "fixture", SessionId = "fixture", SessionSecret = "fixture-secret",
                    ExpiresAt = DateTimeOffset.UtcNow.AddDays(2)
                }, null)), CancellationToken.None);
        if (seedExpiredSession)
        {
            // Persist an expired credential-bearing stored session, then hand the service a
            // fresh coordinator so no in-memory usable snapshot survives (restart parity).
            var sessionPath = Path.Join(sessionRoot!, "deezer", "zarz-signed-session.json");
            var stored = JsonSerializer.Deserialize<ZarzSignedSession>(
                await File.ReadAllTextAsync(sessionPath))!;
            stored.ExpiresAt = DateTimeOffset.UtcNow.AddHours(-1);
            await File.WriteAllTextAsync(sessionPath, JsonSerializer.Serialize(stored));
            sessions = new ZarzSignedSessionCoordinator(NullLogger<ZarzSignedSessionCoordinator>.Instance);
            await sessions.RegisterScopeAsync(options, CancellationToken.None);
        }
        handler.DescriptorTrackId = descriptorTrackId;
        var service = new DeezerPublicDownloadService(
            NullLogger<DeezerPublicDownloadService>.Instance,
            registry ?? new FakeRegistry(),
            sessions,
            serviceProvider);
        var clientField = typeof(DeezerPublicDownloadService).GetField("_client", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        clientField.SetValue(service, new HttpClient(handler, disposeHandler: false));
        return service;
    }

    private static byte[] BuildEncryptedFixture(byte[] plaintext, byte[] key)
    {
        var encrypted = new byte[plaintext.Length];
        Array.Copy(plaintext, encrypted, plaintext.Length);
        var cipher = new Org.BouncyCastle.Crypto.Modes.CbcBlockCipher(new Org.BouncyCastle.Crypto.Engines.BlowfishEngine());
        cipher.Init(true, new Org.BouncyCastle.Crypto.Parameters.ParametersWithIV(
            new Org.BouncyCastle.Crypto.Parameters.KeyParameter(key),
            new byte[] { 0, 1, 2, 3, 4, 5, 6, 7 }));
        for (var block = 0; block * ChunkSize < plaintext.Length; block += 3)
        {
            var output = new byte[ChunkSize];
            for (var offset = 0; offset < ChunkSize; offset += 8)
            {
                cipher.ProcessBlock(plaintext, offset + block * ChunkSize, output, offset);
            }
            output.CopyTo(encrypted, block * ChunkSize);
            cipher.Reset();
            cipher.Init(true, new Org.BouncyCastle.Crypto.Parameters.ParametersWithIV(
                new Org.BouncyCastle.Crypto.Parameters.KeyParameter(key),
                new byte[] { 0, 1, 2, 3, 4, 5, 6, 7 }));
        }
        return encrypted;
    }

    private sealed class StubFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new StubHandler());
        private sealed class StubHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => throw new InvalidOperationException("not used");
        }
    }

    private sealed class FakeRegistry(
        DateTimeOffset? cooldownUntil = null,
        bool forceCoolingDown = false,
        int providerCount = 1) : IDeezerPublicProviderRegistry
    {
        private static readonly DeezerPublicProvider Provider = new(
            "zarz-api", "zarz", "zarz-v2", "https://api.zarz.moe/v2/dl/dzr",
            "https://api.zarz.moe/v1/health", "deezer",
            true, "online", null, null, null, null, null, null,
            RequiresVerification: true);

        public Task<IReadOnlyList<DeezerPublicProvider>> GetProvidersAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<DeezerPublicProvider>>(
                Enumerable.Range(0, Math.Max(1, providerCount))
                    .Select(index => (index == 0 ? Provider : Provider with { Id = $"zarz-api-{index + 1}" }) with { CooldownUntil = cooldownUntil })
                    .ToArray());
        public Task<IReadOnlyList<DeezerPublicProvider>> CheckEnabledProvidersAsync(CancellationToken cancellationToken)
            => GetProvidersAsync(cancellationToken);
        public Task<DeezerPublicProvider?> SetEnabledAsync(string providerId, bool enabled, CancellationToken cancellationToken)
            => Task.FromResult<DeezerPublicProvider?>(Provider);
        public Task RecordSuccessAsync(string providerId, long responseTimeMs, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task RecordFailureAsync(string providerId, string category, long responseTimeMs, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task RecordFailureAsync(string providerId, string category, long responseTimeMs, DateTimeOffset? cooldownUntil, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<bool> IsCoolingDownAsync(string providerId, CancellationToken cancellationToken)
            => Task.FromResult(forceCoolingDown || cooldownUntil > DateTimeOffset.UtcNow);
    }

    private sealed record CapturedRequest(string Path, Dictionary<string, string> Headers, string Body);

    private sealed class RoutingHandler : HttpMessageHandler
    {
        public List<CapturedRequest> Requests { get; } = [];
        public string DescriptorTrackId { get; set; } = "4567";
        public bool FailDescriptor { get; set; }
        public bool BootstrapChallenge { get; set; }
        public byte[]? MediaBytes { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            Requests.Add(new CapturedRequest(request.RequestUri!.AbsolutePath, headers, body));

            if (request.RequestUri.AbsolutePath.Contains("/bootstrap", StringComparison.Ordinal))
            {
                if (BootstrapChallenge)
                {
                    return Json("""{"challenge_id":"chl_fixture"}""");
                }
                var expiry = DateTimeOffset.UtcNow.AddHours(5).ToString("o");
                return Json($$"""{"session_id":"session-reissued","session_secret":"secret-reissued","expires_at":"{{expiry}}"}""");
            }
            if (request.RequestUri.AbsolutePath.EndsWith("/v2/tickets", StringComparison.Ordinal))
            {
                return Json("""{"ticket_id":"ticket-1"}""");
            }
            if (request.RequestUri.AbsolutePath.EndsWith("/v2/dl/dzr", StringComparison.Ordinal))
            {
                if (FailDescriptor)
                {
                    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                    {
                        Content = new StringContent(
                            """{"error":"Provider temporarily unavailable","code":"PROVIDER_UNAVAILABLE","origin":"provider","retryable":true,"retry_mode":"same_operation","retry_after_seconds":10}""")
                    };
                }
                return Json($$"""{"success":true,"direct_downloadable":false,"deezer_track_id":"{{DescriptorTrackId}}","download_url":"https://cdn.example/media/1/2/3/4567/abcdef0123456789.flac"}""");
            }
            if (MediaBytes is not null)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(MediaBytes)
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(string json)
            => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}
