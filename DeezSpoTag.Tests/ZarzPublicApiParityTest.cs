using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Download.Amazon;
using DeezSpoTag.Services.Download.Deezer;
using DeezSpoTag.Services.Download.Qobuz;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Tidal;
using DeezSpoTag.Integrations.Deezer;
using DeezSpoTag.Integrations.Qobuz;
using DeezSpoTag.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Synthetic  protocol vectors derived from pinned Mornye references, independent of the
/// C# implementation under test.
///
/// Reference pins (do not substitute floating main):
/// - Mornye-Extension 0b320242f739857e9fe70117c5c6c859205fa0ba:
///   sources/{amazon,qobuz-web,tidal-web}/manifest.json, index.js signedJSON/signedTicket and
///   tests/{amazon_retry,amazon_resolution,qobuz_fallback,tidal_fallback,session_callback}.test.cjs.
/// - Mornye 4907776908cbcc88063a94336c9ebc0bf5d05a0a:
///   rust_backend/crates/extensions/src/signed_session/{protocol,coordinator,exchange,fetch,store}.rs.
///
/// Only protocol-shaped literals and synthetic credentials are recorded here. The pinned projects
/// are GPL-3.0 licensed (their COPYING/NOTICE remain with the upstream projects); no upstream
/// source code is copied into this repository.
/// </summary>
[Collection("DataRoot Environment")]
public sealed class PublicApiParityTest : IDisposable
{
    private static readonly SemaphoreSlim EnvironmentGate = new(1, 1);
    private readonly string _root;
    private readonly string? _previousDataRoot;

    public PublicApiParityTest()
    {
        EnvironmentGate.Wait();
        _root = Path.Join(Path.GetTempPath(), "deezspotag-zarz-parity-" + Path.GetRandomFileName());
        Directory.CreateDirectory(_root);
        _previousDataRoot = Environment.GetEnvironmentVariable("DEEZSPOTAG_DATA_DIR");
        Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", _root);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", _previousDataRoot);
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best effort cleanup.
        }
        EnvironmentGate.Release();
    }

    private const string PinnedExtensionCommit = "0b320242f739857e9fe70117c5c6c859205fa0ba";
    private const string PinnedHostCommit = "4907776908cbcc88063a94336c9ebc0bf5d05a0a";
    private const string SessionId = "session-fixture-001";
    private const string Secret = "secret-fixture-001";
    private const string Nonce = "a1b2c3d4e5f60718293a4b5c";
    private static readonly DateTimeOffset FixedTimestamp =
        DateTimeOffset.Parse("2026-12-03T04:05:06.789Z", CultureInfo.InvariantCulture);

    public static IEnumerable<object[]> SigningVectors()
    {
        const string prefix = "ZARZ-HMAC-V1\n";
        const string tail = "\n2026-12-03T04:05:06.789Z\na1b2c3d4e5f60718293a4b5c\n" + SessionId + "\n";
        yield return
        [
            "Amazon descriptor body",
            "POST", "/dl/amazeamazeamaze", """{"asin":"B0TEST0001","codec":"flac"}""", "amzn@2.2.0",
            "9712e652def48f6e87e6ec03602314016cea55275adf0852c48886d94595f620",
            prefix + "POST\n/dl/amazeamazeamaze\n\n9712e652def48f6e87e6ec03602314016cea55275adf0852c48886d94595f620" + tail + "amzn@2.2.0\nextension",
            "oZoM_MOOGckZ97i6-8DzzQABzJlgmx8Bxj4CBKiH6l4"
        ];
        yield return
        [
            "Query-bearing URL signs the escaped path only",
            "GET", "/dl/amazeamazeamaze?region=us", "", "amzn@2.2.0",
            "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
            prefix + "GET\n/dl/amazeamazeamaze\n\ne3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855" + tail + "amzn@2.2.0\nextension",
            "gBZGcCQBZcUsWxjhMj5J54TUwE9ky6IKxv-R0SCihro"
        ];
        yield return
        [
            "Empty ticket body",
            "POST", "/tickets", "", "amzn@2.2.0",
            "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
            prefix + "POST\n/tickets\n\ne3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855" + tail + "amzn@2.2.0\nextension",
            "5w2KaCukoB6hVgQlTw6JwubYwn4sDJBbeGzk7N-O350"
        ];
        yield return
        [
            "Unicode body is signed as UTF-8",
            "POST", "/dl/qbz", """{"title":"Grüße","n":1}""", "qobuz-web@1.1.0",
            "5df7f24dcff7a06142318f5f698013cf225265e597a1498aca071cabc3a85ca9",
            prefix + "POST\n/dl/qbz\n\n5df7f24dcff7a06142318f5f698013cf225265e597a1498aca071cabc3a85ca9" + tail + "qobuz-web@1.1.0\nextension",
            "TBt9VOBzPw5WwLXdYW0J9VrzWzJG4mVje6qmfQJF1M8"
        ];
        yield return
        [
            "Qobuz full URL descriptor body",
            "POST", "/dl/qbz", """{"url":"https://open.qobuz.com/track/12345","id":"12345"}""", "qobuz-web@1.1.0",
            "755496c8e096a2632f0aa97d07806d5e64b8ac6279a02419f3d093e37363854b",
            prefix + "POST\n/dl/qbz\n\n755496c8e096a2632f0aa97d07806d5e64b8ac6279a02419f3d093e37363854b" + tail + "qobuz-web@1.1.0\nextension",
            "u7lDishiQlCMzUSSxjd-D9JqaV4Dtgna1VNOjVxzghI"
        ];
        yield return
        [
            "Changed Tidal body changes the signature",
            "POST", "/dl/tid", """{"id":"98765","quality":"HI_RES_LOSSLESS"}""", "tidal-web@1.1.0",
            "6876ee4c864ca5c23f01a90fb41e449e09324a7f93d11aba82bfec993e235bea",
            prefix + "POST\n/dl/tid\n\n6876ee4c864ca5c23f01a90fb41e449e09324a7f93d11aba82bfec993e235bea" + tail + "tidal-web@1.1.0\nextension",
            "ryx0c5bQAdgg5pJ_VYHn1OIkUiFo4kDKG5eOLE1GAXs"
        ];
    }

    [Theory]
    [MemberData(nameof(SigningVectors))]
    public void SigningVector_MatchesPinnedReference(
        string label,
        string method,
        string path,
        string body,
        string appVersion,
        string expectedBodyHash,
        string expectedCanonicalText,
        string expectedSignature)
    {
        Assert.False(string.IsNullOrWhiteSpace(label));
        var vector = BuildVector(method, path, body, appVersion);
        Assert.Equal(expectedBodyHash, vector.BodyHash);
        Assert.Equal(expectedCanonicalText, vector.CanonicalText);
        Assert.Equal(expectedSignature, vector.Signature);
    }

    public static IEnumerable<object[]> ResourceKeyVectors()
    {
        yield return ["amazeamazeamaze", "B0TEST0001", "09bd4d137c8395e3fb4ed778df12796b7998bc66081114ad9903f4d160bba549"];
        yield return ["qbz", "https://open.qobuz.com/track/12345", "f1e5062ccbf13365f84232cecd339b8accbd10c6f9d92e9973c5e76e551e1528"];
        yield return ["tid", "98765", "628835f69776a800d64a8d598d08c0c34c26b08512a4ed165753e20d521e7b32"];
        yield return ["dzr", "https://www.deezer.com/track/12345", "912a1b7044b7f31030c2a61f26fd1c42be40040bc6634836f83e0e494a2923a8"];
    }

    [Theory]
    [MemberData(nameof(ResourceKeyVectors))]
    public void ResourceHash_UsesTheResourceActuallySentInTheDescriptorBody(
        string prefix,
        string resourceKey,
        string expectedHash)
    {
        var method = typeof(SessionClient).GetMethod(
            "BuildResourceHash", BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(method);
        var actual = method!.Invoke(null, [prefix, resourceKey]) as string;
        Assert.Equal(expectedHash, actual);
    }

    [Fact]
    public void AllFourProviders_UseTheSharedSignedClientWithTheirOwnIdentity()
    {
        var amazon = Options(typeof(AmazonDownloadService), CreateAmazonService());
        var qobuz = Options(typeof(QobuzDownloadService), CreateQobuzService());
        var tidal = Options(typeof(TidalDownloadService), CreateTidalService());
        var deezer = Options(typeof(DeezerPublicDownloadService), CreateDeezerService());

        Assert.Equal("amazon", amazon.Source);
        Assert.Equal("amazeamazeamaze", amazon.ResourcePrefix);
        Assert.Equal("amzn@2.3.12", amazon.AppVersion);
        Assert.Equal("qobuz", qobuz.Source);
        Assert.Equal("qbz", qobuz.ResourcePrefix);
        Assert.Equal("qobuz-web@1.2.21", qobuz.AppVersion);
        Assert.Equal("tidal", tidal.Source);
        Assert.Equal("tid", tidal.ResourcePrefix);
        Assert.Equal("tidal-web@1.2.5", tidal.AppVersion);
        Assert.Equal("/dl/tid", tidal.DownloadPath);
        Assert.Equal("https://api.zarz.moe/v2", tidal.BaseUrl);
        Assert.Equal("deezer", deezer.Source);
        Assert.Equal("dzr", deezer.ResourcePrefix);
        Assert.Equal("deezer@1.3.5", deezer.AppVersion);
        Assert.Equal("/dl/dzr", deezer.DownloadPath);
        Assert.Equal("Deezer", deezer.ProviderName);
        Assert.All(new[] { amazon, qobuz, tidal, deezer }, options =>
            Assert.Equal("https://api.zarz.moe/v2", options.BaseUrl));
    }

    [Theory]
    [InlineData(0, false, false)]
    [InlineData(30, true, true)]
    [InlineData(3600 - 1, true, true)]
    [InlineData(3600, true, true)]
    public void SessionExpiry_UsesServerBoundaryAndPreservesUnknownExpiry(
        int secondsFromExpiry,
        bool expectedUsable,
        bool expectedNeedsRefresh)
    {
        var now = FixedTimestamp;
        var session = new SignedSession
        {
            SessionId = SessionId,
            SessionSecret = Secret,
            ExpiresAt = now.AddSeconds(secondsFromExpiry)
        };
        Assert.Equal(expectedUsable, Invoke(session, "IsUsableAt", now));
        Assert.Equal(expectedNeedsRefresh, Invoke(session, "NeedsRefreshAt", now));
    }

    [Fact]
    public void SessionExpiry_UnknownExpiryIsUsableWithoutAnInventedDeadline()
    {
        var now = FixedTimestamp;
        var unknown = new SignedSession { SessionId = SessionId, SessionSecret = Secret };
        Assert.True(Invoke(unknown, "IsUsableAt", now));
        Assert.False(Invoke(unknown, "NeedsRefreshAt", now));

        var blocked = new SignedSession
        {
            SessionId = SessionId,
            SessionSecret = Secret,
            Generation = 4,
            BlockedGeneration = 4
        };
        Assert.False(Invoke(blocked, "IsUsableAt", now));
        Assert.False(Invoke(new SignedSession(), "IsUsableAt", now));
    }

    [Theory]
    [InlineData(401, "SESSION_INVALID", "gateway", "bootstrap_session", ResponseDisposition.SessionInvalid)]
    [InlineData(428, "VERIFY_REQUIRED", "gateway", "verify", ResponseDisposition.VerificationRequired)]
    [InlineData(403, "REQUEST_AUTH_INVALID", "gateway", "", ResponseDisposition.RequestAuthenticationInvalid)]
    [InlineData(401, "SESSION_INVALID", "provider", "bootstrap_session", ResponseDisposition.None)]
    [InlineData(403, "REQUEST_AUTH_INVALID", "gateway", "verify", ResponseDisposition.None)]
    [InlineData(503, "PROVIDER_UNAVAILABLE", "provider", "", ResponseDisposition.None)]
    public void CanonicalGatewayContract_RequiresExactStatusOriginCodeAndAction(
        int status,
        string code,
        string origin,
        string action,
        ResponseDisposition expected)
    {
        var method = typeof(SignedSessionCoordinator).GetMethod(
            "Classify", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);
        var result = method!.Invoke(null, [
            (HttpStatusCode)status,
            new ErrorContract { Code = code, Origin = origin, Action = action }
        ]);
        Assert.Equal(expected, result);
    }

    [Fact]
    public void RetryAfter_ParsesNumericSecondsAndHttpDate()
    {
        var numeric = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        numeric.Headers.TryAddWithoutValidation("Retry-After", " 42 ");
        Assert.Equal(42, SignedSessionContract.ReadRetryAfterSeconds(numeric, null));

        var date = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        var value = DateTimeOffset.UtcNow.AddSeconds(75).ToString("R", CultureInfo.InvariantCulture);
        date.Headers.TryAddWithoutValidation("Retry-After", value);
        Assert.Equal(75, SignedSessionContract.ReadRetryAfterSeconds(date, null));

        var bodyOnly = SignedSessionContract.ReadRetryAfterSeconds(
            null, """{"error":"slow","retry_after_seconds":19}""");
        Assert.Equal(19, bodyOnly);
    }

    [Fact]
    public void MalformedNestedContract_DoesNotBecomeAGatewayAction()
    {
        var parse = typeof(SignedSessionCoordinator).GetMethod(
            "ParseContract", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(parse);
        var nested = """{"error":{"code":"SESSION_INVALID","origin":"gateway","action":"bootstrap_session"}}""";
        var contract = Assert.IsType<ErrorContract>(parse!.Invoke(null, [nested]));
        Assert.Equal(string.Empty, contract.Code);
        Assert.Equal(string.Empty, contract.Origin);
    }

    [Fact]
    public void ReferencePins_RemainExplicit()
    {
        Assert.Equal(40, PinnedExtensionCommit.Length);
        Assert.Equal(40, PinnedHostCommit.Length);
        Assert.Contains("0b320242", PinnedExtensionCommit, StringComparison.Ordinal);
        Assert.Contains("49077769", PinnedHostCommit, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("poll_existing", 1, "ticket-owned")]
    [InlineData("new_ticket", 2, "ticket-second")]
    public async Task TicketLoop_RetainsOrRenewsTheTicketStrictlyByMode(
        string retryMode, int expectedTickets, string secondTicket)
    {
        var bodies = new Queue<string>([
            """{"error":"retry","origin":"provider","code":"PROVIDER_BUSY","retryable":true,"retry_mode":"poll_existing"}""".Replace("poll_existing", retryMode),
            """{}"""
        ]);
        var sent = new List<string>();
        var delays = new List<TimeSpan>();
        Func<string, CancellationToken, Task<HttpResponseMessage>> send = (ticket, _) =>
        {
            sent.Add(ticket);
            return Task.FromResult(new HttpResponseMessage(
                sent.Count == 1 ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK)
            { Content = new StringContent(bodies.Dequeue()) });
        };

        using var response = await InvokeTicketLoopAsync(send, delays);

        Assert.True(response.IsSuccessStatusCode);
        Assert.Equal(2, sent.Count);
        Assert.Equal(expectedTickets, sent.Distinct().Count());
        Assert.Equal("ticket-owned", sent[0]);
        Assert.Equal(secondTicket, sent[1]);
        Assert.Single(delays);
        Assert.True(delays[0] >= TimeSpan.FromMilliseconds(250));
        Assert.True(delays[0] < TimeSpan.FromMilliseconds(4000 + 1000));
    }

    [Fact]
    public async Task SameOperation_IsOwnedByTheSignedClientAndNotRetriedByTheTicketLoop()
    {
        var sends = 0;
        Func<string, CancellationToken, Task<HttpResponseMessage>> send = (_, _) =>
        {
            sends++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent("""{"origin":"provider","code":"PROVIDER_UNAVAILABLE","retryable":true,"retry_mode":"same_operation"}""")
            });
        };

        using var response = await InvokeTicketLoopAsync(send, []);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(1, sends);
    }

    [Fact]
    public async Task TerminalContract_DoesNotRetryAndDoesNotBecomeAProviderOutage()
    {
        var sends = 0;
        Func<string, CancellationToken, Task<HttpResponseMessage>> send = (_, _) =>
        {
            sends++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
            {
                Content = new StringContent("""{"origin":"provider","code":"TRACK_NOT_FOUND","retryable":false,"retry_mode":"none"}""")
            });
        };

        using var response = await InvokeTicketLoopAsync(send, []);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(1, sends);
    }

    [Fact]
    public async Task LongAdvertisedWait_DefersWithoutSendingBeforeTheAuthoritativeTime()
    {
        var sends = 0;
        Func<string, CancellationToken, Task<HttpResponseMessage>> send = (_, _) =>
        {
            sends++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("""{"origin":"gateway","code":"RATE_LIMITED","retryable":true,"retry_mode":"poll_existing","retry_after_seconds":120}""")
            });
        };

        var error = await Assert.ThrowsAsync<TimeoutException>(async () => await InvokeTicketLoopAsync(send, []));

        Assert.Equal(1, sends);
        var contract = DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.GetErrorContract(error);
        Assert.NotNull(contract);
        Assert.Equal(120, contract!.RetryAfterSeconds);
        Assert.NotNull(DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.GetRetryAfterUtc(error));
    }

    [Fact]
    public async Task CancellationBeforeRequestAndDuringDeferral_DoesNotBecomeAnAbsenceVerdict()
    {
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var sends = 0;
        Func<string, CancellationToken, Task<HttpResponseMessage>> send = (_, _) =>
        {
            sends++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await InvokeTicketLoopAsync(send, [], canceled.Token));
        Assert.Equal(0, sends);

        using var during = new CancellationTokenSource();
        var secondSends = 0;
        Func<string, CancellationToken, Task<HttpResponseMessage>> secondSend = (_, _) =>
        {
            secondSends++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent("""{"origin":"provider","code":"BUSY","retryable":true,"retry_mode":"poll_existing"}""")
            });
        };
        var delays = new List<TimeSpan>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await InvokeTicketLoopAsync(secondSend, delays, during.Token, delayWork: (_, _) =>
            {
                during.Cancel();
                return Task.CompletedTask;
            }));
        Assert.Equal(1, secondSends);
    }

    [Fact]
    public async Task TicketLoop_StopsAfterFiveTotalAttempts()
    {
        var sends = 0;
        Func<string, CancellationToken, Task<HttpResponseMessage>> send = (_, _) =>
        {
            sends++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent("""{"origin":"provider","code":"BUSY","retryable":true,"retry_mode":"new_ticket"}""")
            });
        };

        using var response = await InvokeTicketLoopAsync(send, []);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(5, sends);
    }

    [Theory]
    [InlineData(true, false, true, 0, true)]
    [InlineData(false, false, true, 0, false)]
    [InlineData(true, true, false, 0, false)]
    [InlineData(true, true, true, 0, true)]
    [InlineData(true, false, true, 60, false)]
    [InlineData(true, false, true, -60, true)]
    public void PublicRouteEligibility_UsesSessionAndAuthoritativeDeadlineOnly(
        bool enabled, bool requiresVerification, bool sessionUsable, int retrySeconds, bool expected)
    {
        var now = DateTimeOffset.UtcNow;
        Assert.Equal(expected, SignedSessionContract.IsPublicRouteEligible(
            enabled, requiresVerification, sessionUsable,
            retrySeconds == 0 ? null : now.AddSeconds(retrySeconds), now));
    }

    [Theory]
    [InlineData("amazon")]
    [InlineData("qobuz")]
    [InlineData("tidal")]
    public async Task SessionStatus_ReportsCurrentLocalStateWithoutMintingRequests(string provider)
    {
        var client = ClientFor(provider, new RecordingHandler(_ =>
            throw new InvalidOperationException("status must not send a request")));
        var status = await client.GetStatusAsync(CancellationToken.None);
        Assert.False(status.Authenticated);
        Assert.Equal("missing", status.Status);
        Assert.Null(status.ExpiresAtUtc);

        var expired = new SignedSession
        {
            InstallId = "install-fixture", SessionId = SessionId, SessionSecret = Secret,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1)
        };
        Seed(provider, expired);
        status = await client.GetStatusAsync(CancellationToken.None);
        Assert.Equal("expired", status.Status);

        expired.ExpiresAt = null;
        expired.Generation = 2;
        expired.BlockedGeneration = 2;
        Seed(provider, expired);
        status = await client.GetStatusAsync(CancellationToken.None);
        Assert.Equal("verification_required", status.Status);

        expired.BlockedGeneration = null;
        Seed(provider, expired);
        status = await client.GetStatusAsync(CancellationToken.None);
        Assert.Equal("verified", status.Status);
        Assert.True(status.Authenticated);
        Assert.Null(status.ExpiresAtUtc);
    }

    private static HttpResponseMessage SessionJson(string body)
        => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static string ExpiryIn(TimeSpan fromNow)
        => DateTimeOffset.UtcNow.Add(fromNow).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task OnDemandRefresh_WithoutReplacementExpiry_PreservesBoundaryAndRotatesCredentials(string provider)
    {
        foreach (var body in new[]
        {
            "{}",
            """{"session_id":"session-rotated","session_secret":"secret-rotated"}""",
            """{"session_id":"session-rotated","session_secret":"secret-rotated","expires_at":"unknown"}"""
        })
        {
            var current = new SignedSession
            {
                InstallId = "install-fixture", SessionId = SessionId, SessionSecret = Secret,
                ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30)
            };
            Seed(provider, current);
            var handler = new RecordingHandler(request =>
                request.RequestUri!.AbsolutePath == "/v2/session/refresh"
                    ? SessionJson(body)
                    : throw new InvalidOperationException("Refresh must use the saved session without bootstrapping."));
            var client = ClientFor(provider, handler);

            var refreshed = await client.RefreshSessionAsync(current.Copy(), CancellationToken.None);

            Assert.Equal(current.ExpiresAt, refreshed.ExpiresAt);
            Assert.Equal(current.InstallId, refreshed.InstallId);
            Assert.Equal(body == "{}" ? SessionId : "session-rotated", refreshed.SessionId);
            Assert.Equal(body == "{}" ? Secret : "secret-rotated", refreshed.SessionSecret);
            Assert.Single(handler.Requests);
            Assert.Equal(SessionId, ReadSession(provider)!.SessionId);
        }
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task OnDemandSession_UnknownBootstrapExpiry_ServesThreeFilesAcrossReopen(string provider)
    {
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/v2/bootstrap" => SessionJson("""{"session_id":"session-noexpiry","session_secret":"secret-noexpiry"}"""),
            "/v2/tickets" => SessionJson("""{"ticket_id":"fixture-ticket"}"""),
            var path when path == "/v2" + OptionsFor(provider).DownloadPath => SessionJson("""{"success":true}"""),
            _ => throw new InvalidOperationException("Unexpected request during on-demand session batch.")
        });

        for (var file = 0; file < 3; file++)
        {
            // A new coordinator/client reads the durable session for each file.
            var client = ClientFor(provider, handler);
            var ticket = await client.RequestTicketAsync("12345", CancellationToken.None);
            using var descriptor = await client.SendSignedRequestAsync(
                HttpMethod.Post, OptionsFor(provider).DownloadPath, Encoding.UTF8.GetBytes("{}"),
                new Dictionary<string, string> { ["X-Zarz-Ticket"] = ticket }, CancellationToken.None);
            Assert.Equal(HttpStatusCode.OK, descriptor.StatusCode);
            var status = await client.GetStatusAsync(CancellationToken.None);
            Assert.True(status.Authenticated);
            Assert.Equal("verified", status.Status);
            Assert.Null(status.ExpiresAtUtc);
        }

        Assert.Single(handler.Requests.Where(request => request.Path.StartsWith("/v2/bootstrap", StringComparison.Ordinal)));
        Assert.Equal(3, handler.Requests.Count(request => request.Path == "/v2/tickets"));
        Assert.Equal(3, handler.Requests.Count(request => request.Path == "/v2" + OptionsFor(provider).DownloadPath));
        Assert.DoesNotContain(handler.Requests, request => request.Path.Contains("/session/refresh", StringComparison.Ordinal));
        var stored = Assert.IsType<SignedSession>(ReadSession(provider));
        Assert.Equal("session-noexpiry", stored.SessionId);
        Assert.Equal("secret-noexpiry", stored.SessionSecret);
        Assert.Null(stored.ExpiresAt);
        Assert.True(stored.IsUsable);
    }

    [Fact]
    public async Task RefreshSessionIfDue_NoStoredSession_ReturnsFalseWithoutRequests()
    {
        var handler = new RecordingHandler(_ =>
            SessionJson("""{"session_id":"unexpected","session_secret":"unexpected","expires_at":"2099-01-01T00:00:00Z"}"""));
        var client = ClientFor("deezer", handler);

        var usable = await client.RefreshSessionIfDueAsync(CancellationToken.None);

        Assert.False(usable);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task RefreshSessionIfDue_UsableNotDue_ReturnsTrueWithoutRequests()
    {
        Seed("deezer", new SignedSession
        {
            InstallId = "install-fixture", SessionId = SessionId, SessionSecret = Secret,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(2)
        });
        var handler = new RecordingHandler(_ =>
            SessionJson("""{"session_id":"unexpected","session_secret":"unexpected","expires_at":"2099-01-01T00:00:00Z"}"""));
        var client = ClientFor("deezer", handler);

        var usable = await client.RefreshSessionIfDueAsync(CancellationToken.None);

        Assert.True(usable);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task RefreshSessionIfDue_UsableDue_RefreshesAndExtendsSession()
    {
        Seed("deezer", new SignedSession
        {
            InstallId = "install-fixture", SessionId = SessionId, SessionSecret = Secret,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30)
        });
        var newExpiry = ExpiryIn(TimeSpan.FromHours(5));
        var handler = new RecordingHandler(request =>
            request.RequestUri!.AbsolutePath.Contains("/session/refresh", StringComparison.Ordinal)
                ? SessionJson($$"""{"session_id":"{{SessionId}}","session_secret":"{{Secret}}","expires_at":"{{newExpiry}}"}""")
                : SessionJson("""{"error":"unexpected request"}"""));
        var client = ClientFor("deezer", handler);

        var usable = await client.RefreshSessionIfDueAsync(CancellationToken.None);

        Assert.True(usable);
        var request = Assert.Single(handler.Requests);
        Assert.Contains("/session/refresh", request.Path, StringComparison.Ordinal);
        var stored = ReadSession("deezer");
        Assert.NotNull(stored);
        Assert.Equal(DateTimeOffset.Parse(newExpiry, CultureInfo.InvariantCulture), stored!.ExpiresAt);
    }

    [Fact]
    public async Task RefreshSessionIfDue_ExpiredVerifiedInstall_BootstrapReissuesSession()
    {
        Seed("deezer", new SignedSession
        {
            InstallId = "install-fixture", SessionId = SessionId, SessionSecret = Secret,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(-1)
        });
        var handler = new RecordingHandler(request =>
            request.RequestUri!.AbsolutePath.Contains("/bootstrap", StringComparison.Ordinal)
                ? SessionJson($$"""{"session_id":"session-reissued","session_secret":"secret-reissued","expires_at":"{{ExpiryIn(TimeSpan.FromHours(5))}}"}""")
                : SessionJson("""{"error":"unexpected request"}"""));
        var client = ClientFor("deezer", handler);

        var usable = await client.RefreshSessionIfDueAsync(CancellationToken.None);

        Assert.True(usable);
        Assert.Single(handler.Requests);
        Assert.Equal("session-reissued", ReadSession("deezer")!.SessionId);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task RefreshSessionIfDue_ExpiredStoredSession_BootstrapReissuesForEveryProvider(string provider)
    {
        Seed(provider, new SignedSession
        {
            InstallId = "install-fixture", SessionId = SessionId, SessionSecret = Secret,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(-1)
        });
        var handler = new RecordingHandler(request =>
            request.RequestUri!.AbsolutePath.Contains("/bootstrap", StringComparison.Ordinal)
                ? SessionJson($$"""{"session_id":"session-reissued","session_secret":"secret-reissued","expires_at":"{{ExpiryIn(TimeSpan.FromHours(5))}}"}""")
                : SessionJson("""{"error":"unexpected request"}"""));
        var client = ClientFor(provider, handler);

        var usable = await client.RefreshSessionIfDueAsync(CancellationToken.None);

        Assert.True(usable);
        Assert.Single(handler.Requests);
        Assert.Contains("/bootstrap", handler.Requests[0].Path, StringComparison.Ordinal);
        Assert.Equal("session-reissued", ReadSession(provider)!.SessionId);
    }

    [Fact]
    public async Task RefreshSessionIfDue_ExpiredBootstrapChallenge_ReturnsFalseWithoutThrowing()
    {
        Seed("deezer", new SignedSession
        {
            InstallId = "install-fixture", SessionId = SessionId, SessionSecret = Secret,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(-1)
        });
        var handler = new RecordingHandler(request =>
            request.RequestUri!.AbsolutePath.Contains("/bootstrap", StringComparison.Ordinal)
                ? SessionJson("""{"challenge_id":"chl_fixture"}""")
                : SessionJson("""{"error":"unexpected request"}"""));
        var client = ClientFor("deezer", handler);

        var usable = await client.RefreshSessionIfDueAsync(CancellationToken.None);

        Assert.False(usable);
        // The expired verified record is retained for a later silent reissue; it is
        // simply not usable until the user re-verifies or the gateway reissues it.
        Assert.False(ReadSession("deezer")!.IsUsableAt(DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task GatewayInvalidation_IsScopedToOneProviderAndLeavesOtherSessionsUsable()
    {
        var coordinator = new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance);
        foreach (var provider in new[] { "amazon", "qobuz", "tidal" })
        {
            var path = Path.Join(_root, provider, "zarz-signed-session.json");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new SignedSession
            {
                InstallId = "install-fixture",
                SessionId = "session-" + provider,
                SessionSecret = "secret-fixture",
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(2)
            }));
        }
        var amazon = new SignedSession
        {
            InstallId = "install-fixture", SessionId = "session-amazon",
            SessionSecret = "secret-fixture", ExpiresAt = DateTimeOffset.UtcNow.AddHours(2)
        };
        var disposition = await coordinator.ProcessResponseAsync(
            "amazon", amazon, HttpStatusCode.Unauthorized,
            """{"origin":"gateway","code":"SESSION_INVALID","action":"bootstrap_session"}""",
            CancellationToken.None);

        Assert.Equal(ResponseDisposition.SessionInvalid, disposition);
        Assert.False(await coordinator.HasUsableSessionAsync("amazon", CancellationToken.None));
        Assert.True(await coordinator.HasUsableSessionAsync("qobuz", CancellationToken.None));
        Assert.True(await coordinator.HasUsableSessionAsync("tidal", CancellationToken.None));
    }

    [Fact]
    public async Task FourVerifiedProviders_RetainSessionsWhenGatewayRequiresReferenceHeaders()
    {
        var providers = new[] { "qobuz", "tidal", "amazon", "deezer" };
        foreach (var provider in providers)
        {
            Seed(provider, new SignedSession
            {
                InstallId = "install-" + provider,
                SessionId = "session-" + provider,
                SessionSecret = Secret,
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(2)
            });
        }

        var requiredHeaders = new[]
        {
            "X-Zarz-Session", "X-Zarz-Timestamp", "X-Zarz-Nonce", "X-Zarz-Body-SHA256",
            "X-Zarz-Signature", "X-Zarz-App-Version", "X-Zarz-Platform"
        };
        foreach (var provider in providers.Concat(providers.Reverse()))
        {
            // A fresh client/coordinator reloads each saved session. The gateway checks
            // literal external protocol names, independently of local naming constants.
            var handler = new RecordingHandler(request =>
            {
                var valid = requiredHeaders.All(header => request.Headers.Contains(header))
                    && !request.Headers.Any(header => header.Key.StartsWith("X--", StringComparison.Ordinal));
                return valid
                    ? SessionJson("""{"ticket_id":"fixture-ticket"}""")
                    : new HttpResponseMessage(HttpStatusCode.Unauthorized)
                    {
                        Content = new StringContent(
                            """{"origin":"gateway","code":"SESSION_INVALID","action":"bootstrap_session"}""")
                    };
            });
            var client = ClientFor(provider, handler);

            Assert.Equal("fixture-ticket", await client.RequestTicketAsync("12345", CancellationToken.None));
            Assert.Single(handler.Requests);
            foreach (var verifiedProvider in providers)
            {
                var status = await new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance)
                    .GetStatusAsync(verifiedProvider, CancellationToken.None);
                Assert.True(status.Authenticated, verifiedProvider);
                Assert.Equal("session-" + verifiedProvider, ReadSession(verifiedProvider)!.SessionId);
            }
        }
    }

    public static IEnumerable<object[]> ProviderWireIdentities()
    {
        yield return ["amazon", "Amazon", "amzn@2.2.0", "/dl/amazeamazeamaze", "amazeamazeamaze", "B0TEST0001",
            "09bd4d137c8395e3fb4ed778df12796b7998bc66081114ad9903f4d160bba549"];
        yield return ["qobuz", "Qobuz", "qobuz-web@1.1.0", "/dl/qbz", "qbz", "https://open.qobuz.com/track/12345",
            "f1e5062ccbf13365f84232cecd339b8accbd10c6f9d92e9973c5e76e551e1528"];
        yield return ["tidal", "Tidal", "tidal-web@1.1.0", "/dl/tid", "tid", "98765",
            "628835f69776a800d64a8d598d08c0c34c26b08512a4ed165753e20d521e7b32"];
        yield return ["deezer", "Deezer", "deezer@1.3.5", "/dl/dzr", "dzr", "https://www.deezer.com/track/12345",
            "912a1b7044b7f31030c2a61f26fd1c42be40040bc6634836f83e0e494a2923a8"];
    }

    [Theory]
    [MemberData(nameof(ProviderWireIdentities))]
    public async Task TicketAndDescriptor_UseTheSameResourceHashAndIdentity(
        string provider, string name, string appVersion, string path, string prefix, string resourceKey, string expectedHash)
    {
        var handler = new RecordingHandler(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/tickets", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"ticket_id":"fixture-ticket"}""") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{}""") });
        var timings = new List<(string Stage, long ElapsedMs, bool Succeeded)>();
        var client = ClientFor(provider, handler,
            recordTiming: (stage, elapsedMs, succeeded) => timings.Add((stage, elapsedMs, succeeded)));
        Seed(provider, new SignedSession
        {
            InstallId = "install-fixture",
            SessionId = SessionId,
            SessionSecret = Secret,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(2)
        });

        var ticket = await client.RequestTicketAsync(resourceKey, CancellationToken.None);
        var ticketStatus = await new SignedSessionCoordinator(
            NullLogger<SignedSessionCoordinator>.Instance)
            .GetStatusAsync(provider, CancellationToken.None);
        Assert.NotNull(ticketStatus.DownloadEntitlementConfirmedAtUtc);
        using var descriptor = await client.SendSignedRequestAsync(
            HttpMethod.Post, path, Encoding.UTF8.GetBytes("{}"),
            new Dictionary<string, string> { ["X-Zarz-Ticket"] = ticket }, CancellationToken.None);

        Assert.Equal("fixture-ticket", ticket);
        Assert.Contains(timings, timing => timing.Stage == "provider-session" && timing.Succeeded && timing.ElapsedMs >= 0);
        Assert.Contains(timings, timing => timing.Stage == "ticket" && timing.Succeeded && timing.ElapsedMs >= 0);
        Assert.Contains(timings, timing => timing.Stage == "download" && timing.Succeeded && timing.ElapsedMs >= 0);
        var ticketRequest = Assert.Single(handler.Requests.Where(r => r.Path.EndsWith("/tickets", StringComparison.Ordinal)));
        var ticketBody = JsonDocument.Parse(ticketRequest.Body).RootElement;
        Assert.Equal(prefix, ticketBody.GetProperty("provider").GetString());
        Assert.Equal("download_ticket", ticketBody.GetProperty("capability").GetString());
        Assert.Equal(expectedHash, ticketBody.GetProperty("resource_hash").GetString());

        var media = handler.Requests.First(r => r.Path.EndsWith(path, StringComparison.Ordinal));
        Assert.Equal("fixture-ticket", media.Headers["X-Zarz-Ticket"]);
        Assert.Equal(appVersion, media.Headers["X-Zarz-App-Version"]);
        Assert.Equal("extension", media.Headers["X-Zarz-Platform"]);
        Assert.False(string.IsNullOrWhiteSpace(media.Headers["X-Zarz-Signature"]));
        Assert.Equal(appVersion, handler.Requests[0].Headers["X-Zarz-App-Version"]);
        Assert.Equal(name, OptionsFor(provider).ProviderName);
    }

    [Theory]
    [MemberData(nameof(ProviderWireIdentities))]
    public async Task UnusableTicketResponse_DoesNotRecordDownloadEntitlement(
        string provider, string name, string appVersion, string path, string prefix, string resourceKey, string expectedHash)
    {
        var handler = new RecordingHandler(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/tickets", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{}""") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{}""") });
        var client = ClientFor(provider, handler);
        Seed(provider, new SignedSession
        {
            InstallId = "install-fixture",
            SessionId = SessionId,
            SessionSecret = Secret,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(2)
        });

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => client.RequestTicketAsync(resourceKey, CancellationToken.None));
        var status = await new SignedSessionCoordinator(
            NullLogger<SignedSessionCoordinator>.Instance)
            .GetStatusAsync(provider, CancellationToken.None);
        Assert.Null(status.DownloadEntitlementConfirmedAtUtc);
    }

    [Theory]
    [InlineData("amazon", HttpStatusCode.Unauthorized, """{"origin":"gateway","code":"SESSION_INVALID","action":"bootstrap_session"}""")]
    [InlineData("qobuz", HttpStatusCode.PreconditionRequired, """{"origin":"gateway","code":"VERIFY_REQUIRED","action":"verify"}""")]
    [InlineData("tidal", HttpStatusCode.Unauthorized, """{"origin":"gateway","code":"SESSION_INVALID","action":"bootstrap_session"}""")]
    public async Task CanonicalGatewayActions_DriveExactlyOneSessionTransition(
        string provider, HttpStatusCode status, string contractBody)
    {
        var mediaCalls = 0;
        var bootstrapCalls = 0;
        var handler = new RecordingHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/bootstrap", StringComparison.Ordinal))
            {
                bootstrapCalls++;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"session_id":"session-new","session_secret":"secret-new","expires_at":"2099-01-01T00:00:00Z","auth_url":"https://auth.example.test/challenge"}""")
                };
            }
            mediaCalls++;
            return mediaCalls == 1
                ? new HttpResponseMessage(status) { Content = new StringContent(contractBody) }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{}""") };
        });
        var timings = new List<(string Stage, long ElapsedMs, bool Succeeded)>();
        var client = ClientFor(provider, handler,
            recordTiming: (stage, elapsedMs, succeeded) => timings.Add((stage, elapsedMs, succeeded)));
        Seed(provider, new SignedSession
        {
            InstallId = "install-fixture",
            SessionId = SessionId,
            SessionSecret = Secret,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(2)
        });

        using var response = await client.SendSignedRequestAsync(
            HttpMethod.Post, "/dl/test", Encoding.UTF8.GetBytes("{}"), null, CancellationToken.None);
        Assert.True(response.IsSuccessStatusCode);
        Assert.Equal(1, bootstrapCalls);
        Assert.Equal(2, mediaCalls);
        Assert.Equal("session-new", handler.Requests.Last().Headers["X-Zarz-Session"]);
        Assert.Contains(timings, timing => timing.Stage == "download" && !timing.Succeeded && timing.ElapsedMs >= 0);
        Assert.Contains(timings, timing => timing.Stage == "download" && timing.Succeeded && timing.ElapsedMs >= 0);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task VerificationRequiredDuringTicketBatch_ReissuesOnceAndUsesReplacementForFollowingFiles(string provider)
    {
        var ticketCalls = 0;
        var bootstrapCalls = 0;
        var handler = new RecordingHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/bootstrap", StringComparison.Ordinal))
            {
                bootstrapCalls++;
                return SessionJson($$"""{"session_id":"session-reissued","session_secret":"secret-reissued","expires_at":"{{ExpiryIn(TimeSpan.FromHours(5))}}"}""");
            }
            ticketCalls++;
            return ticketCalls == 2
                ? new HttpResponseMessage(HttpStatusCode.PreconditionRequired)
                {
                    Content = new StringContent("""{"origin":"gateway","code":"VERIFY_REQUIRED","action":"verify"}""")
                }
                : SessionJson($$"""{"ticket_id":"ticket-{{ticketCalls}}"}""");
        });
        var client = ClientFor(provider, handler);
        Seed(provider, new SignedSession
        {
            InstallId = "install-fixture", SessionId = SessionId, SessionSecret = Secret,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(2)
        });

        for (var item = 0; item < 3; item++)
        {
            Assert.StartsWith("ticket-", await client.RequestTicketAsync($"saved-id-{item}", CancellationToken.None));
        }

        Assert.Equal(1, bootstrapCalls);
        Assert.Equal(4, ticketCalls);
        var tickets = handler.Requests.Where(r => r.Path.EndsWith("/tickets", StringComparison.Ordinal)).ToArray();
        Assert.Equal(new[] { SessionId, SessionId, "session-reissued", "session-reissued" },
            tickets.Select(r => r.Headers["X-Zarz-Session"]));
        Assert.Equal("session-reissued", ReadSession(provider)!.SessionId);
        Assert.Null(ReadSession(provider)!.BlockedGeneration);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task VerificationRequiredBootstrapChallenge_StopsWithoutRetryAndRetainsChallenge(string provider)
    {
        var handler = new RecordingHandler(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/bootstrap", StringComparison.Ordinal)
                ? SessionJson("""{"auth_url":"https://auth.example.test/challenge"}""")
                : new HttpResponseMessage(HttpStatusCode.PreconditionRequired)
                {
                    Content = new StringContent("""{"origin":"gateway","code":"VERIFY_REQUIRED","action":"verify"}""")
                });
        var client = ClientFor(provider, handler);
        Seed(provider, new SignedSession
        {
            InstallId = "install-fixture", SessionId = SessionId, SessionSecret = Secret,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(2)
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.RequestTicketAsync("saved-id", CancellationToken.None));

        Assert.Equal(2, handler.Requests.Count);
        Assert.Equal(1, handler.Requests.Count(r => r.Path.EndsWith("/tickets", StringComparison.Ordinal)));
        Assert.Equal(1, handler.Requests.Count(r => r.Path.EndsWith("/bootstrap", StringComparison.Ordinal)));
        var stored = ReadSession(provider)!;
        Assert.False(stored.IsUsableAt(DateTimeOffset.UtcNow));
        Assert.NotNull(stored.VerificationUrl);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task ReissuedSessionRejectedAgain_DoesNotBootstrapOrRetryIndefinitely(string provider)
    {
        var handler = new RecordingHandler(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/bootstrap", StringComparison.Ordinal)
                ? SessionJson($$"""{"session_id":"session-reissued","session_secret":"secret-reissued","expires_at":"{{ExpiryIn(TimeSpan.FromHours(5))}}"}""")
                : new HttpResponseMessage(HttpStatusCode.PreconditionRequired)
                {
                    Content = new StringContent("""{"origin":"gateway","code":"VERIFY_REQUIRED","action":"verify"}""")
                });
        var client = ClientFor(provider, handler);
        Seed(provider, new SignedSession
        {
            InstallId = "install-fixture", SessionId = SessionId, SessionSecret = Secret,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(2)
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.RequestTicketAsync("saved-id", CancellationToken.None));

        Assert.Equal(1, handler.Requests.Count(r => r.Path.EndsWith("/bootstrap", StringComparison.Ordinal)));
        Assert.Equal(2, handler.Requests.Count(r => r.Path.EndsWith("/tickets", StringComparison.Ordinal)));
        Assert.False(ReadSession(provider)!.IsUsableAt(DateTimeOffset.UtcNow));
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task Provider503SameOperation_IsRetriedAtMostTwiceWithTheSameTicket(string provider)
    {
        var calls = 0;
        var handler = new RecordingHandler(request =>
        {
            calls++;
            return calls <= 2
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("""{"origin":"provider","code":"PROVIDER_UNAVAILABLE","retryable":true,"retry_mode":"same_operation","retry_after_seconds":1}""")
                }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{}""") };
        });
        var client = ClientFor(provider, handler);
        Seed(provider, new SignedSession
        {
            InstallId = "install-fixture",
            SessionId = SessionId,
            SessionSecret = Secret,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(2)
        });

        using var response = await client.SendSignedRequestAsync(
            HttpMethod.Post, "/dl/test", Encoding.UTF8.GetBytes("""{"id":"1"}"""),
            new Dictionary<string, string> { ["X-Zarz-Ticket"] = "ticket-owned" }, CancellationToken.None);

        Assert.True(response.IsSuccessStatusCode);
        Assert.Equal(3, calls);
        Assert.All(handler.Requests, request =>
        {
            Assert.Equal("ticket-owned", request.Headers["X-Zarz-Ticket"]);
            Assert.Equal("""{"id":"1"}""", request.Body);
        });
        Assert.Equal(3, handler.Requests.Select(r => r.Headers["X-Zarz-Nonce"]).Distinct().Count());
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task TicketFailure_PreservesTheOriginalStructuredContract(string provider)
    {
        const string body = """{"error":"slow down","origin":"gateway","code":"RATE_LIMITED","retryable":true,"retry_mode":"new_ticket","retry_after_seconds":17}""";
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent(body)
        });
        var client = ClientFor(provider, handler);
        Seed(provider, new SignedSession
        {
            InstallId = "install-fixture", SessionId = SessionId, SessionSecret = Secret,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(2)
        });

        var failure = await Assert.ThrowsAsync<HttpRequestException>(async () =>
            await client.RequestTicketAsync("resource", CancellationToken.None));

        var contract = DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.GetErrorContract(failure);
        Assert.NotNull(contract);
        Assert.Equal("RATE_LIMITED", contract!.Code);
        Assert.Equal("new_ticket", contract.RetryMode);
        Assert.Equal(17, contract.RetryAfterSeconds);
        Assert.Equal(429, DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.GetHttpStatusCode(failure));
        Assert.NotNull(DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier.GetRetryAfterUtc(failure));
        Assert.Single(handler.Requests);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task GrantExchange_RejectsMissingFieldsButAllowsUnknownExpiry(string provider)
    {
        var exchangeResponses = new Queue<string>([
            """{"session_id":"","session_secret":"secret","expires_at":"2099-01-01T00:00:00Z"}""",
            """{"session_id":"session-new","session_secret":"secret-new","expires_at":"not-a-date"}"""
        ]);
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
        var options = OptionsFor(provider, (_, _, _, _, _, _, _) =>
            Task.FromResult(exchangeResponses.Dequeue()));
        var client = new SessionClient(options, () => new HttpClient(handler),
            new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance));
        var blocked = new SignedSession
        {
            InstallId = "install-fixture", SessionId = SessionId, SessionSecret = Secret,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(2), Generation = 2, BlockedGeneration = 2
        };
        Seed(provider, blocked);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await client.CompleteVerificationAsync("grant-synthetic", CancellationToken.None));
        Assert.Equal(SessionId, ReadSession(provider)!.SessionId);

        await client.CompleteVerificationAsync("grant-synthetic-2", CancellationToken.None);
        var persisted = ReadSession(provider)!;
        Assert.Equal("session-new", persisted.SessionId);
        Assert.Null(persisted.ExpiresAt);
        Assert.True(persisted.IsUsableAt(DateTimeOffset.UtcNow));
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task RefreshStage_DoesNotRecurseIntoAnotherRefresh(string provider)
    {
        var handler = new RecordingHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/session/refresh", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"session_id":"session-refreshed","session_secret":"secret-refreshed","expires_at":"2099-01-01T00:00:00Z"}""")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{}""") };
        });
        var client = ClientFor(provider, handler);
        Seed(provider, new SignedSession
        {
            InstallId = "install-fixture", SessionId = SessionId, SessionSecret = Secret,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30)
        });

        using var response = await client.SendSignedRequestAsync(
            HttpMethod.Post, "/dl/test", Encoding.UTF8.GetBytes("{}"), null, CancellationToken.None);

        Assert.True(response.IsSuccessStatusCode);
        Assert.Equal(1, handler.Requests.Count(r => r.Path.EndsWith("/session/refresh", StringComparison.Ordinal)));
        Assert.Equal(1, handler.Requests.Count(r => r.Path.EndsWith("/dl/test", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task DueRefreshRejectedAtGateway_BootstrapsInSameOperationAndSendsUnderReplacementSession()
    {
        // A definitive rejection during a due renewal bootstraps once in the same
        // operation and sends under the replacement session.
        var refreshCalls = 0;
        var bootstrapCalls = 0;
        var handler = new RecordingHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/session/refresh", StringComparison.Ordinal))
            {
                refreshCalls++;
                return new HttpResponseMessage(HttpStatusCode.Unauthorized)
                {
                    Content = new StringContent("""{"origin":"gateway","code":"SESSION_INVALID","action":"bootstrap_session"}""")
                };
            }
            if (path.EndsWith("/bootstrap", StringComparison.Ordinal))
            {
                bootstrapCalls++;
                return SessionJson($$"""{"session_id":"session-reissued","session_secret":"secret-reissued","expires_at":"{{ExpiryIn(TimeSpan.FromHours(5))}}"}""");
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{}""") };
        });
        var client = ClientFor("deezer", handler);
        Seed("deezer", new SignedSession
        {
            InstallId = "install-fixture", SessionId = SessionId, SessionSecret = Secret,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30)
        });

        using var response = await client.SendSignedRequestAsync(
            HttpMethod.Post, "/dl/test", Encoding.UTF8.GetBytes("{}"), null, CancellationToken.None);

        Assert.True(response.IsSuccessStatusCode);
        Assert.Equal(1, refreshCalls);
        Assert.Equal(1, bootstrapCalls);
        var download = Assert.Single(handler.Requests, request =>
            request.Path.EndsWith("/dl/test", StringComparison.Ordinal));
        Assert.Equal("session-reissued", download.Headers["X-Zarz-Session"]);
    }

    [Fact]
    public async Task DueRefreshRejectedAtGateway_BootstrapChallenge_FailsVerificationRequiredInSameOperation()
    {
        var refreshCalls = 0;
        var bootstrapCalls = 0;
        var handler = new RecordingHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/session/refresh", StringComparison.Ordinal))
            {
                refreshCalls++;
                return new HttpResponseMessage(HttpStatusCode.Unauthorized)
                {
                    Content = new StringContent("""{"origin":"gateway","code":"SESSION_INVALID","action":"bootstrap_session"}""")
                };
            }
            if (path.EndsWith("/bootstrap", StringComparison.Ordinal))
            {
                bootstrapCalls++;
                return SessionJson("""{"challenge_id":"chl_fixture"}""");
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{}""") };
        });
        var client = ClientFor("deezer", handler);
        Seed("deezer", new SignedSession
        {
            InstallId = "install-fixture", SessionId = SessionId, SessionSecret = Secret,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30)
        });

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.SendSignedRequestAsync(
                HttpMethod.Post, "/dl/test", Encoding.UTF8.GetBytes("{}"), null, CancellationToken.None));

        Assert.Contains("verification is required", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, refreshCalls);
        Assert.Equal(1, bootstrapCalls);
        Assert.DoesNotContain(handler.Requests, request =>
            request.Path.EndsWith("/dl/test", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DueRefreshRejectedAtGateway_BootstrapTransientFailure_SurfacesTransientNotVerification()
    {
        var refreshCalls = 0;
        var bootstrapCalls = 0;
        var handler = new RecordingHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/session/refresh", StringComparison.Ordinal))
            {
                refreshCalls++;
                return new HttpResponseMessage(HttpStatusCode.Unauthorized)
                {
                    Content = new StringContent("""{"origin":"gateway","code":"SESSION_INVALID","action":"bootstrap_session"}""")
                };
            }
            if (path.EndsWith("/bootstrap", StringComparison.Ordinal))
            {
                bootstrapCalls++;
                throw new HttpRequestException("bootstrap transport unavailable");
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{}""") };
        });
        var client = ClientFor("deezer", handler);
        Seed("deezer", new SignedSession
        {
            InstallId = "install-fixture", SessionId = SessionId, SessionSecret = Secret,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30)
        });

        var failure = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.SendSignedRequestAsync(
                HttpMethod.Post, "/dl/test", Encoding.UTF8.GetBytes("{}"), null, CancellationToken.None));

        Assert.Equal(1, refreshCalls);
        Assert.Equal(1, bootstrapCalls);
        Assert.DoesNotContain("verification is required", failure.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RefreshRateLimited_StillUsableLease_ContinuesWithCurrentSessionWithoutBootstrap()
    {
        var refreshCalls = 0;
        var bootstrapCalls = 0;
        var handler = new RecordingHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/session/refresh", StringComparison.Ordinal))
            {
                refreshCalls++;
                return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                {
                    Content = new StringContent("""{"origin":"gateway","code":"RATE_LIMITED","retryable":true,"retry_mode":"same_operation","retry_after_seconds":1}""")
                };
            }
            if (path.EndsWith("/bootstrap", StringComparison.Ordinal))
            {
                bootstrapCalls++;
                return SessionJson($$"""{"session_id":"session-reissued","session_secret":"secret-reissued","expires_at":"{{ExpiryIn(TimeSpan.FromHours(5))}}"}""");
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{}""") };
        });
        var client = ClientFor("deezer", handler);
        Seed("deezer", new SignedSession
        {
            InstallId = "install-fixture", SessionId = SessionId, SessionSecret = Secret,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30)
        });

        using var response = await client.SendSignedRequestAsync(
            HttpMethod.Post, "/dl/test", Encoding.UTF8.GetBytes("{}"), null, CancellationToken.None);

        Assert.True(response.IsSuccessStatusCode);
        Assert.Equal(1, refreshCalls);
        Assert.Equal(0, bootstrapCalls);
        var download = Assert.Single(handler.Requests, request =>
            request.Path.EndsWith("/dl/test", StringComparison.Ordinal));
        Assert.Equal(SessionId, download.Headers["X-Zarz-Session"]);
    }

    [Fact]
    public async Task ReplacedSession_ResendsTheSameTicketUnderTheReplacementSession()
    {
        // Restored ticket handling: a definitive session rejection retries the signed request
        // under the replacement session without an extra ticket-issuance cycle.
        var bootstrapCalls = 0;
        var ticketCalls = 0;
        var downloadCalls = 0;
        var downloadHeaders = new List<IReadOnlyDictionary<string, string>>();
        var handler = new RecordingHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/tickets", StringComparison.Ordinal))
            {
                ticketCalls++;
                return SessionJson($$"""{"ticket_id":"ticket-{{ticketCalls}}"}""");
            }
            if (path.EndsWith("/bootstrap", StringComparison.Ordinal))
            {
                bootstrapCalls++;
                return SessionJson($$"""{"session_id":"session-reissued","session_secret":"secret-reissued","expires_at":"{{ExpiryIn(TimeSpan.FromHours(5))}}"}""");
            }
            if (path.EndsWith("/session/refresh", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized)
                {
                    Content = new StringContent("""{"origin":"gateway","code":"SESSION_INVALID","action":"bootstrap_session"}""")
                };
            }
            downloadCalls++;
            downloadHeaders.Add(request.Headers.ToDictionary(
                pair => pair.Key,
                pair => string.Join(",", pair.Value),
                StringComparer.OrdinalIgnoreCase));
            return downloadCalls == 1
                ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
                {
                    Content = new StringContent("""{"origin":"gateway","code":"SESSION_INVALID","action":"bootstrap_session"}""")
                }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{}""") };
        });
        var client = ClientFor("deezer", handler);
        Seed("deezer", new SignedSession
        {
            InstallId = "install-fixture", SessionId = SessionId, SessionSecret = Secret,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(2)
        });

        using var response = await SignedSessionContract.SendTicketedDownloadAsync(
            token => client.RequestTicketAsync("https://www.deezer.com/track/12345", token),
            (ticket, token) => client.SendSignedRequestAsync(
                HttpMethod.Post, "/dl/dzr", Encoding.UTF8.GetBytes("""{"id":"12345"}"""),
                new Dictionary<string, string> { ["X-Zarz-Ticket"] = ticket }, token),
            CancellationToken.None);

        Assert.True(response.IsSuccessStatusCode);
        Assert.Equal(1, bootstrapCalls);
        Assert.Equal(1, ticketCalls);
        Assert.Equal(2, downloadHeaders.Count);
        Assert.Equal("ticket-1", downloadHeaders[0]["X-Zarz-Ticket"]);
        Assert.Equal(SessionId, downloadHeaders[0]["X-Zarz-Session"]);
        Assert.Equal("ticket-1", downloadHeaders[1]["X-Zarz-Ticket"]);
        Assert.Equal("session-reissued", downloadHeaders[1]["X-Zarz-Session"]);
        var stored = ReadSession("deezer");
        Assert.NotNull(stored);
        Assert.Equal("session-reissued", stored!.SessionId);
        Assert.True(stored.HasCredentials && stored.IsUsableAt(DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task BeginVerification_WithUsableStoredSession_ReturnsNullWithoutGatewayProbe()
    {
        // Restored BeginVerification: a usable stored session is already authenticated, so
        // verification returns null without contacting the gateway. Renewal happens lazily
        // on the next signed dispatch when the refresh skew is entered.
        var bootstrapCalls = 0;
        var newExpiry = ExpiryIn(TimeSpan.FromHours(5));
        var handler = new RecordingHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/session/refresh", StringComparison.Ordinal))
            {
                return SessionJson($$"""{"session_id":"session-rotated","session_secret":"secret-rotated","expires_at":"{{newExpiry}}"}""");
            }
            if (path.EndsWith("/tickets", StringComparison.Ordinal))
            {
                return SessionJson("""{"ticket_id":"ticket-after-verify"}""");
            }
            bootstrapCalls++;
            return SessionJson("""{"error":"unexpected bootstrap"}""");
        });
        var client = ClientFor("deezer", handler);
        Seed("deezer", new SignedSession
        {
            InstallId = "install-fixture", SessionId = SessionId, SessionSecret = Secret,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30)
        });

        var verificationUrl = await client.BeginVerificationAsync(CancellationToken.None);

        Assert.Null(verificationUrl);
        Assert.Equal(0, bootstrapCalls);
        Assert.Empty(handler.Requests);
        var stored = ReadSession("deezer");
        Assert.NotNull(stored);
        Assert.Equal(SessionId, stored!.SessionId);
        Assert.Equal(Secret, stored.SessionSecret);
        Assert.Null(stored.GatewayConfirmedAtUtc);

        // The next signed dispatch enters the refresh skew, rotates the credentials, and
        // issues its ticket under the rotated session.
        var reopened = ClientFor("deezer", handler);
        var ticket = await reopened.RequestTicketAsync("https://www.deezer.com/track/12345", CancellationToken.None);
        Assert.Equal("ticket-after-verify", ticket);
        var ticketRequest = handler.Requests.Last(request =>
            request.Path.EndsWith("/tickets", StringComparison.Ordinal));
        Assert.Equal("session-rotated", ticketRequest.Headers["X-Zarz-Session"]);
    }

    [Fact]
    public async Task BeginVerification_UsableStoredSession_DoesNotProbeGateway()
    {
        // With a usable stored session there is no renewal to fail: BeginVerification does
        // not contact the gateway at all, so a transient refresh answer cannot surface.
        var bootstrapCalls = 0;
        var handler = new RecordingHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/session/refresh", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("""{"error":"temporarily busy"}""")
                };
            }
            bootstrapCalls++;
            return SessionJson("""{"auth_url":"https://auth.example.test/challenge"}""");
        });
        var client = ClientFor("deezer", handler);
        Seed("deezer", new SignedSession
        {
            InstallId = "install-fixture", SessionId = SessionId, SessionSecret = Secret,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(30)
        });

        var verificationUrl = await client.BeginVerificationAsync(CancellationToken.None);

        Assert.Null(verificationUrl);
        Assert.Equal(0, bootstrapCalls);
        Assert.Empty(handler.Requests);
        var stored = ReadSession("deezer");
        Assert.NotNull(stored);
        Assert.Equal(SessionId, stored!.SessionId);
        Assert.True(stored.HasCredentials && stored.IsUsableAt(DateTimeOffset.UtcNow));
        Assert.Null(stored.GatewayConfirmedAtUtc);
    }

    [Fact]
    public async Task BeginVerification_ExpiredStoredSession_MintsChallengeWithoutRefreshProbe()
    {
        var bootstrapCalls = 0;
        var handler = new RecordingHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/session/refresh", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized)
                {
                    Content = new StringContent("""{"origin":"gateway","code":"SESSION_INVALID","action":"bootstrap_session"}""")
                };
            }
            bootstrapCalls++;
            return SessionJson("""{"auth_url":"https://auth.example.test/challenge"}""");
        });
        var client = ClientFor("deezer", handler);
        Seed("deezer", new SignedSession
        {
            InstallId = "install-fixture", SessionId = SessionId, SessionSecret = Secret,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1)
        });

        var verificationUrl = await client.BeginVerificationAsync(CancellationToken.None);

        Assert.NotNull(verificationUrl);
        Assert.Equal(1, bootstrapCalls);
        Assert.Single(handler.Requests);
        Assert.Contains("/bootstrap", handler.Requests[0].Path, StringComparison.Ordinal);
        var stored = ReadSession("deezer");
        Assert.NotNull(stored);
        Assert.False(stored!.HasCredentials);
    }

    [Fact]
    public async Task BeginVerification_WithoutAStoredSessionGoesStraightToBootstrap()
    {
        var refreshCalls = 0;
        var handler = new RecordingHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/session/refresh", StringComparison.Ordinal))
            {
                refreshCalls++;
                return SessionJson("""{"error":"unexpected refresh"}""");
            }
            return SessionJson("""{"auth_url":"https://auth.example.test/challenge"}""");
        });
        var client = ClientFor("deezer", handler);

        var verificationUrl = await client.BeginVerificationAsync(CancellationToken.None);

        Assert.NotNull(verificationUrl);
        Assert.Equal(0, refreshCalls);
    }

    [Fact]
    public async Task TicketIssuedUnderReplacedSession_IsDispatchedWithoutReissueUnderTheReplacement()
    {
        // Restored ticket handling: a ticket minted under session A is dispatched as-is when
        // the stored session is replaced before dispatch; no extra ticket cycle is forced.
        var ticketCalls = 0;
        var downloadHeaders = new List<IReadOnlyDictionary<string, string>>();
        var handler = new RecordingHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/tickets", StringComparison.Ordinal))
            {
                ticketCalls++;
                return SessionJson($$"""{"ticket_id":"ticket-{{ticketCalls}}"}""");
            }
            downloadHeaders.Add(request.Headers.ToDictionary(
                pair => pair.Key,
                pair => string.Join(",", pair.Value),
                StringComparer.OrdinalIgnoreCase));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{}""") };
        });
        var client = ClientFor("deezer", handler);
        Seed("deezer", new SignedSession
        {
            InstallId = "install-fixture", SessionId = SessionId, SessionSecret = Secret,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(2)
        });
        var staleTicket = await client.RequestTicketAsync("https://www.deezer.com/track/12345", CancellationToken.None);

        // Concurrent recovery replaces the stored credentials before the download dispatch.
        // Same session id, rotated secret: generation identity is the credential pair.
        Seed("deezer", new SignedSession
        {
            InstallId = "install-fixture", SessionId = SessionId, SessionSecret = "secret-reissued",
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(2)
        });

        var firstIssue = true;
        Task<string> IssueTicket(CancellationToken token)
        {
            if (firstIssue)
            {
                firstIssue = false;
                return Task.FromResult(staleTicket);
            }
            return client.RequestTicketAsync("https://www.deezer.com/track/12345", token);
        }

        using var response = await SignedSessionContract.SendTicketedDownloadAsync(
            IssueTicket,
            (ticket, token) => client.SendSignedRequestAsync(
                HttpMethod.Post, "/dl/dzr", Encoding.UTF8.GetBytes("""{"id":"12345"}"""),
                new Dictionary<string, string> { ["X-Zarz-Ticket"] = ticket }, token),
            CancellationToken.None);

        Assert.True(response.IsSuccessStatusCode);
        Assert.Equal("ticket-1", staleTicket);
        var download = Assert.Single(downloadHeaders);
        Assert.Equal("ticket-1", download["X-Zarz-Ticket"]);
        Assert.Equal(SessionId, download["X-Zarz-Session"]);
    }

    [Fact]
    public async Task ExpiredSession_BatchOfThree_RecoversOnceAndNeverUsesTheExpiredCredentials()
    {
        var bootstrapCalls = 0;
        var ticketSessions = new List<string>();
        var downloadSessions = new List<string>();
        var handler = new RecordingHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/tickets", StringComparison.Ordinal))
            {
                ticketSessions.Add(request.Headers.TryGetValues("X-Zarz-Session", out var ticketSession) ? string.Join(",", ticketSession) : string.Empty);
                return SessionJson("""{"ticket_id":"ticket-batch"}""");
            }
            if (path.EndsWith("/bootstrap", StringComparison.Ordinal))
            {
                bootstrapCalls++;
                return SessionJson($$"""{"session_id":"session-reissued","session_secret":"secret-reissued","expires_at":"{{ExpiryIn(TimeSpan.FromHours(5))}}"}""");
            }
            downloadSessions.Add(request.Headers.TryGetValues("X-Zarz-Session", out var downloadSession) ? string.Join(",", downloadSession) : string.Empty);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{}""") };
        });
        var client = ClientFor("deezer", handler);
        Seed("deezer", new SignedSession
        {
            InstallId = "install-fixture", SessionId = SessionId, SessionSecret = Secret,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1)
        });

        for (var item = 0; item < 3; item++)
        {
            using var response = await SignedSessionContract.SendTicketedDownloadAsync(
                token => client.RequestTicketAsync("https://www.deezer.com/track/12345", token),
                (ticket, token) => client.SendSignedRequestAsync(
                    HttpMethod.Post, "/dl/dzr", Encoding.UTF8.GetBytes("""{"id":"12345"}"""),
                    new Dictionary<string, string> { ["X-Zarz-Ticket"] = ticket }, token),
                CancellationToken.None);
            Assert.True(response.IsSuccessStatusCode);
        }

        Assert.Equal(1, bootstrapCalls);
        Assert.Equal(3, ticketSessions.Count);
        Assert.All(ticketSessions, session => Assert.Equal("session-reissued", session));
        Assert.Equal(3, downloadSessions.Count);
        Assert.All(downloadSessions, session => Assert.Equal("session-reissued", session));
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task ExpiredStoredSession_RecoversBeforeTicketForEveryProvider(string provider)
    {
        Seed(provider, new SignedSession
        {
            InstallId = "install-fixture", SessionId = SessionId, SessionSecret = Secret,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(-1)
        });
        var handler = new RecordingHandler(request => request.RequestUri!.AbsolutePath switch
        {
            var path when path.EndsWith("/bootstrap", StringComparison.Ordinal)
                => SessionJson($$"""{"session_id":"session-reissued","session_secret":"secret-reissued","expires_at":"{{ExpiryIn(TimeSpan.FromHours(5))}}"}"""),
            var path when path.EndsWith("/tickets", StringComparison.Ordinal)
                => SessionJson("""{"ticket_id":"fixture-ticket"}"""),
            _ => throw new InvalidOperationException("Unexpected request during expired-session recovery.")
        });
        var client = ClientFor(provider, handler);

        var ticket = await client.RequestTicketAsync("saved-id", CancellationToken.None);

        Assert.Equal("fixture-ticket", ticket);
        Assert.Single(handler.Requests, r => r.Path.EndsWith("/bootstrap", StringComparison.Ordinal));
        var bootstrapIndex = handler.Requests.FindIndex(r => r.Path.EndsWith("/bootstrap", StringComparison.Ordinal));
        var ticketIndex = handler.Requests.FindIndex(r => r.Path.EndsWith("/tickets", StringComparison.Ordinal));
        Assert.True(bootstrapIndex >= 0);
        Assert.True(ticketIndex > bootstrapIndex);
        Assert.Equal("session-reissued", ReadSession(provider)!.SessionId);
    }

    [Fact]
    public async Task VerificationBlockedGeneration_ReBootstrapsOnAutomaticDispatchAfterReopen()
    {
        Seed("deezer", new SignedSession
        {
            InstallId = "install-fixture", SessionId = SessionId, SessionSecret = Secret,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(2),
            Generation = 3,
            BlockedGeneration = 3,
            BlockedReason = SignedSessionContract.BlockedReasonVerification
        });
        var bootstrapCalls = 0;
        var handler = new RecordingHandler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/bootstrap", StringComparison.Ordinal))
            {
                bootstrapCalls++;
                return SessionJson($$"""{"session_id":"session-reissued","session_secret":"secret-reissued","expires_at":"{{ExpiryIn(TimeSpan.FromHours(5))}}"}""");
            }
            if (path.EndsWith("/tickets", StringComparison.Ordinal))
            {
                return SessionJson("""{"ticket_id":"ticket-after-bootstrap"}""");
            }
            return SessionJson("""{"error":"unexpected request"}""");
        });
        var client = ClientFor("deezer", handler);

        var ticket = await client.RequestTicketAsync("https://www.deezer.com/track/12345", CancellationToken.None);

        Assert.Equal("ticket-after-bootstrap", ticket);
        Assert.Equal(1, bootstrapCalls);
        var stored = ReadSession("deezer");
        Assert.NotNull(stored);
        Assert.Equal("session-reissued", stored!.SessionId);
        Assert.Null(stored.BlockedGeneration);
        Assert.Null(stored.BlockedReason);

        // Reopening with a fresh coordinator reuses the re-bootstrapped session without
        // another bootstrap.
        var reopened = ClientFor("deezer", handler);
        Assert.True(await reopened.HasUsableSessionAsync(CancellationToken.None));
        Assert.Equal("ticket-after-bootstrap",
            await reopened.RequestTicketAsync("https://www.deezer.com/track/12345", CancellationToken.None));
        Assert.Equal(1, bootstrapCalls);
    }

    [Fact]
    public async Task NoncanonicalAuthError_DoesNotInvalidateTheUsableSession()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("""{"error":"nope"}""")
        });
        var client = ClientFor("deezer", handler);
        Seed("deezer", new SignedSession
        {
            InstallId = "install-fixture", SessionId = SessionId, SessionSecret = Secret,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(2)
        });

        using var response = await client.SendSignedRequestAsync(
            HttpMethod.Post, "/dl/dzr", Encoding.UTF8.GetBytes("{}"), null, CancellationToken.None);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Single(handler.Requests);
        var stored = ReadSession("deezer");
        Assert.NotNull(stored);
        Assert.True(stored!.HasCredentials && stored.IsUsableAt(DateTimeOffset.UtcNow));
        Assert.Null(stored.BlockedGeneration);
    }

    [Fact]
    public async Task VerifyAllFinalRelease_DoesNotRepeatGatewayOperationAndRequiresConfirmation()
    {
        // The aggregate final release (after each provider was verified one click at a
        // time) must not repeat a gateway operation for the slug, and must only report
        // authenticated for a provider whose saved session carries a gateway confirmation.
        var coordinator = new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance);
        await using var services = new ServiceCollection()
            .AddSingleton(coordinator)
            .BuildServiceProvider();
        var beginCalls = 0;
        Task<string?> Begin(CancellationToken _, string? __)
        {
            beginCalls++;
            return Task.FromResult<string?>("https://should-not-be-called.example.test");
        }

        Seed("qobuz", new SignedSession
        {
            InstallId = "install-fixture", SessionId = SessionId, SessionSecret = Secret,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(2),
            GatewayConfirmedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-1)
        });
        var confirmed = await PublicApiVerificationStart.StartAsync(
            "qobuz", Begin, services, "https://app.example.test",
            CancellationToken.None, deferRetry: false, verifiedProviders: "qobuz");
        var confirmedJson = JsonDocument.Parse(JsonSerializer.Serialize(
            Assert.IsType<OkObjectResult>(confirmed).Value,
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        Assert.True(confirmedJson.RootElement.GetProperty("authenticated").GetBoolean());
        Assert.Equal(0, beginCalls);

        Seed("tidal", new SignedSession
        {
            InstallId = "install-fixture", SessionId = SessionId, SessionSecret = Secret,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(2)
        });
        var unconfirmed = await PublicApiVerificationStart.StartAsync(
            "tidal", Begin, services, "https://app.example.test",
            CancellationToken.None, deferRetry: false, verifiedProviders: "tidal");
        var unconfirmedJson = JsonDocument.Parse(JsonSerializer.Serialize(
            Assert.IsType<OkObjectResult>(unconfirmed).Value,
            new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        Assert.False(unconfirmedJson.RootElement.GetProperty("authenticated").GetBoolean());
        Assert.Equal(0, beginCalls);
    }

    [Fact]
    public async Task RefreshSessionIfDue_VerificationBlockedGeneration_RecoversThroughBootstrap()
    {
        // Restored recovery: a verification-blocked generation is not sticky for the
        // keep-alive; it re-bootstraps fresh credentials like any other blocked generation.
        Seed("deezer", new SignedSession
        {
            InstallId = "install-fixture", SessionId = SessionId, SessionSecret = Secret,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(-1),
            Generation = 3,
            BlockedGeneration = 3,
            BlockedReason = SignedSessionContract.BlockedReasonVerification
        });
        var handler = new RecordingHandler(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/bootstrap", StringComparison.Ordinal)
                ? SessionJson($$"""{"session_id":"session-reissued","session_secret":"secret-reissued","expires_at":"{{ExpiryIn(TimeSpan.FromHours(5))}}"}""")
                : SessionJson("""{"error":"unexpected request"}"""));
        var client = ClientFor("deezer", handler);

        var usable = await client.RefreshSessionIfDueAsync(CancellationToken.None);

        Assert.True(usable);
        Assert.Single(handler.Requests);
        var stored = ReadSession("deezer");
        Assert.NotNull(stored);
        Assert.Equal("session-reissued", stored!.SessionId);
        Assert.Null(stored.BlockedGeneration);
        Assert.Null(stored.BlockedReason);
    }

    [Fact]
    public async Task RefreshSessionIfDue_RequestAuthBlock_RecoversThroughBootstrap()
    {
        // A request-authentication rejection is repaired by fresh credentials, not by user
        // interaction: the keep-alive re-bootstraps and clears the block.
        Seed("deezer", new SignedSession
        {
            InstallId = "install-fixture", SessionId = SessionId, SessionSecret = Secret,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(-1),
            Generation = 3,
            BlockedGeneration = 3,
            BlockedReason = SignedSessionContract.BlockedReasonRequestAuth
        });
        var handler = new RecordingHandler(request =>
            request.RequestUri!.AbsolutePath.EndsWith("/bootstrap", StringComparison.Ordinal)
                ? SessionJson($$"""{"session_id":"session-reissued","session_secret":"secret-reissued","expires_at":"{{ExpiryIn(TimeSpan.FromHours(5))}}"}""")
                : SessionJson("""{"error":"unexpected request"}"""));
        var client = ClientFor("deezer", handler);

        var usable = await client.RefreshSessionIfDueAsync(CancellationToken.None);

        Assert.True(usable);
        var stored = ReadSession("deezer");
        Assert.NotNull(stored);
        Assert.Equal("session-reissued", stored!.SessionId);
        Assert.Null(stored.BlockedGeneration);
        Assert.Null(stored.BlockedReason);
    }

    private static async Task<HttpResponseMessage> InvokeTicketLoopAsync(
        Func<string, CancellationToken, Task<HttpResponseMessage>> send,
        List<TimeSpan> delays,
        CancellationToken cancellationToken = default,
        Func<TimeSpan, CancellationToken, Task>? delayWork = null)
    {
        var issued = 0;
        Func<CancellationToken, Task<string>> issue = _ =>
        {
            issued++;
            return Task.FromResult(issued == 1 ? "ticket-owned" : "ticket-second");
        };
        var method = typeof(SignedSessionContract)
            .GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
            .Single(candidate => candidate.Name == "SendTicketedDownloadWithinBudgetAsync"
                && candidate.GetParameters().Length == 6);
        var delay = (Func<TimeSpan, CancellationToken, Task>)((value, token) =>
        {
            delays.Add(value);
            return delayWork is null ? Task.CompletedTask : delayWork(value, token);
        });
        var task = (Task<HttpResponseMessage>)method.Invoke(null, [
            issue, send, TimeSpan.FromSeconds(60), cancellationToken,
            new FakeClock(DateTimeOffset.UtcNow), delay
        ])!;
        return await task;
    }

    private sealed class FakeClock(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed record RecordedRequest(string Path, string Body, IReadOnlyDictionary<string, string> Headers);

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            var headers = request.Headers.ToDictionary(
                pair => pair.Key,
                pair => string.Join(",", pair.Value),
                StringComparer.OrdinalIgnoreCase);
            Requests.Add(new(request.RequestUri!.AbsolutePath, body, headers));
            return responder(request);
        }
    }

    private SessionClient ClientFor(
        string provider,
        HttpMessageHandler handler,
        Func<HttpClient, Uri, string, string, string, string, CancellationToken, Task<string>>? exchange = null,
        Action<string, long, bool>? recordTiming = null)
        => new(OptionsFor(provider, exchange), () => new HttpClient(handler),
            new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance),
            recordTiming: recordTiming);

    private static SessionClientOptions OptionsFor(
        string provider,
        Func<HttpClient, Uri, string, string, string, string, CancellationToken, Task<string>>? exchange = null)
    {
        var identity = ProviderWireIdentities()
            .First(row => string.Equals((string)row[0], provider, StringComparison.Ordinal));
        return new SessionClientOptions(
            provider, (string)identity[1], (string)identity[2], "https://api.zarz.moe/v2",
            (string)identity[3], (string)identity[4],
            SignedSessionContract.BuildBootstrapQuery,
            SignedSessionContract.ResolveVerificationUrl,
            exchange ?? SignedSessionContract.ExchangeGrantAsync,
            SignedSessionContract.RefreshPath);
    }

    private void Seed(string provider, SignedSession session)
    {
        if (provider == "deezer")
        {
            // Deezer has no legacy, unscoped session identity.
            session.ScopeFingerprint = "d96e619bbf28620c921d9de119ac5f30760b37a72ed798cfa984238acb86fa68";
        }
        var path = Path.Join(_root, provider, "zarz-signed-session.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(session));
    }

    private SignedSession? ReadSession(string provider)
    {
        var path = Path.Join(_root, provider, "zarz-signed-session.json");
        return File.Exists(path) ? JsonSerializer.Deserialize<SignedSession>(File.ReadAllText(path)) : null;
    }

    public static IEnumerable<object[]> Providers()
    {
        yield return ["amazon"];
        yield return ["qobuz"];
        yield return ["tidal"];
        yield return ["deezer"];
    }

    private static (string BodyHash, string CanonicalText, string Signature) BuildVector(
        string method,
        string path,
        string body,
        string appVersion)
    {
        var build = typeof(SessionClient).GetMethod(
            "BuildSignedVector",
            BindingFlags.Public | BindingFlags.Static,
            binder: null,
            types: [typeof(string), typeof(string), typeof(string), typeof(HttpMethod), typeof(string), typeof(byte[]), typeof(DateTimeOffset), typeof(string)],
            modifiers: null);
        Assert.NotNull(build);
        var result = build!.Invoke(null, [
            SessionId, Secret, appVersion, new HttpMethod(method), path,
            Encoding.UTF8.GetBytes(body), FixedTimestamp, Nonce
        ]);
        Assert.NotNull(result);
        var type = result!.GetType();
        return (
            (string)type.GetProperty("BodyHash")!.GetValue(result)!,
            (string)type.GetProperty("CanonicalText")!.GetValue(result)!,
            (string)type.GetProperty("Signature")!.GetValue(result)!);
    }

    private static bool Invoke(SignedSession session, string name, DateTimeOffset now)
    {
        var method = typeof(SignedSession).GetMethod(name, BindingFlags.Public | BindingFlags.Instance);
        Assert.NotNull(method);
        return Assert.IsType<bool>(method!.Invoke(session, [now]));
    }

    private static SessionClientOptions Options(Type serviceType, object service)
    {
        var field = serviceType.GetField("_zarz", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return Assert.IsType<SessionClient>(field!.GetValue(service)).Options;
    }

    private static AmazonDownloadService CreateAmazonService()
        => new(NullLogger<AmazonDownloadService>.Instance, null!,
            new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance), null);

    private static QobuzDownloadService CreateQobuzService()
        => new(NullLogger<QobuzDownloadService>.Instance,
            Microsoft.Extensions.Options.Options.Create(new QobuzApiConfig()),
            null!, new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance),
            new StubQobuzProviderRegistry());

    private static TidalDownloadService CreateTidalService()
        => new(NullLogger<TidalDownloadService>.Instance, null!, null!,
            new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance));

    private static DeezerPublicDownloadService CreateDeezerService()
        => new(NullLogger<DeezerPublicDownloadService>.Instance,
            new StubDeezerProviderRegistry(),
            new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance),
            null!);

    private sealed class StubDeezerProviderRegistry : IDeezerPublicProviderRegistry
    {
        public Task<IReadOnlyList<DeezerPublicProvider>> GetProvidersAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<DeezerPublicProvider>>(Array.Empty<DeezerPublicProvider>());

        public Task<IReadOnlyList<DeezerPublicProvider>> CheckEnabledProvidersAsync(CancellationToken cancellationToken)
            => GetProvidersAsync(cancellationToken);

        public Task<DeezerPublicProvider?> SetEnabledAsync(string providerId, bool enabled, CancellationToken cancellationToken)
            => Task.FromResult<DeezerPublicProvider?>(null);

        public Task RecordSuccessAsync(string providerId, long responseTimeMs, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public Task RecordFailureAsync(string providerId, string category, long responseTimeMs, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    private sealed class StubQobuzProviderRegistry : IQobuzPublicProviderRegistry
    {
        public Task<IReadOnlyList<QobuzPublicProvider>> GetProvidersAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<QobuzPublicProvider>>(Array.Empty<QobuzPublicProvider>());

        public Task<IReadOnlyList<QobuzPublicProvider>> CheckEnabledProvidersAsync(CancellationToken cancellationToken)
            => GetProvidersAsync(cancellationToken);

        public Task<QobuzPublicProvider?> SetEnabledAsync(string providerId, bool enabled, CancellationToken cancellationToken)
            => Task.FromResult<QobuzPublicProvider?>(null);

        public Task RecordSuccessAsync(string providerId, long responseTimeMs, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public Task RecordFailureAsync(string providerId, string category, long responseTimeMs, DateTimeOffset? cooldownUntil, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }
}
