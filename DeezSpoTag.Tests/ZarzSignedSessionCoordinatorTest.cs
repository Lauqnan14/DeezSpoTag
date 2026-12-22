using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Download.Shared;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Deterministic regression coverage for signed-session coalescing, invalidation fences and
/// compatibility migration. All fixtures are synthetic and live under an isolated data root.
/// </summary>
[Collection("DataRoot Environment")]
public sealed class ZarzSignedSessionCoordinatorTest : IDisposable
{
    private static readonly SemaphoreSlim EnvironmentGate = new(1, 1);
    private readonly string _root;
    private readonly string? _previousDataRoot;
    private readonly FakeClock _clock = new(DateTimeOffset.Parse("2026-12-03T04:00:00Z"));

    public ZarzSignedSessionCoordinatorTest()
    {
        EnvironmentGate.Wait();
        _root = Path.Join(Path.GetTempPath(), "deezspotag-zarz-session-" + Path.GetRandomFileName());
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

    public static IEnumerable<object[]> Providers()
    {
        yield return ["amazon"];
        yield return ["qobuz"];
        yield return ["tidal"];
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task BackgroundChallengeWithoutCallback_PreservesManualVerificationRecovery(string provider)
    {
        using var handler = new VerificationRecoveryHandler();
        using var http = new HttpClient(handler);
        var coordinator = NewCoordinator();
        var client = new ZarzSessionClient(Options(provider), () => http, coordinator);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.RequestTicketAsync("fixture-track", CancellationToken.None));
        Assert.Contains("verification", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("did not return", failure.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("private-challenge", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("private-secret", failure.Message, StringComparison.Ordinal);
        var pending = ReadSession(provider)!;
        Assert.False(pending.IsUsable);
        Assert.Null(pending.VerificationUrl);
        Assert.False(string.IsNullOrWhiteSpace(pending.InstallId));
        Assert.Equal(1, handler.Calls);

        var url = await client.BeginVerificationAsync(CancellationToken.None, "https://app.example");
        Assert.Contains("/challenge?id=private-challenge", url, StringComparison.Ordinal);
        Assert.Contains("state%3D" + pending.InstallId, url, StringComparison.Ordinal);
        Assert.Equal(pending.InstallId, ReadSession(provider)!.InstallId);
        await client.CompleteVerificationAsync("fixture-grant", CancellationToken.None);
        Assert.True(await client.HasUsableSessionAsync(CancellationToken.None));
        Assert.Equal(3, handler.Calls);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task TicketEntitlementIsDurableAndBoundToTheAcceptedGeneration(string provider)
    {
        Seed(provider, UsableSession(_clock.UtcNow.AddHours(2)));
        var coordinator = NewCoordinator();
        await coordinator.RegisterScopeAsync(Options(provider), CancellationToken.None);
        var signed = ReadSession(provider)!;
        Assert.Null((await coordinator.GetStatusAsync(provider, CancellationToken.None))
            .DownloadEntitlementConfirmedAtUtc);

        await coordinator.ConfirmDownloadEntitlementAsync(provider, signed, CancellationToken.None);
        Assert.Equal(_clock.UtcNow, (await NewCoordinator().GetStatusAsync(provider, CancellationToken.None))
            .DownloadEntitlementConfirmedAtUtc);

        await coordinator.ProcessResponseAsync(provider, signed, HttpStatusCode.PreconditionRequired,
            """{"origin":"gateway","code":"VERIFY_REQUIRED","action":"verify"}""",
            CancellationToken.None);
        Assert.Null((await coordinator.GetStatusAsync(provider, CancellationToken.None))
            .DownloadEntitlementConfirmedAtUtc);
        await coordinator.ConfirmDownloadEntitlementAsync(provider, signed, CancellationToken.None);
        Assert.Null(ReadSession(provider)!.DownloadEntitlementConfirmedAtUtc);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task ExpiredSessionDoesNotExposeTicketEntitlement(string provider)
    {
        var expired = UsableSession(_clock.UtcNow.AddMinutes(-1));
        expired.DownloadEntitlementConfirmedAtUtc = _clock.UtcNow.AddMinutes(-30);
        Seed(provider, expired);
        var coordinator = NewCoordinator();
        await coordinator.RegisterScopeAsync(Options(provider), CancellationToken.None);

        var status = await coordinator.GetStatusAsync(provider, CancellationToken.None);
        Assert.False(status.Authenticated);
        Assert.Null(status.DownloadEntitlementConfirmedAtUtc);
        // A ticket signed by a generation that can no longer be used is not recorded.
        await coordinator.ConfirmDownloadEntitlementAsync(provider, expired, CancellationToken.None);
        Assert.Equal(_clock.UtcNow.AddMinutes(-30), ReadSession(provider)!.DownloadEntitlementConfirmedAtUtc);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task RefreshDoesNotInheritTicketEntitlement(string provider)
    {
        Seed(provider, UsableSession(_clock.UtcNow.AddMinutes(20)));
        var coordinator = NewCoordinator();
        await coordinator.RegisterScopeAsync(Options(provider), CancellationToken.None);
        var oldGeneration = ReadSession(provider)!;
        await coordinator.ConfirmDownloadEntitlementAsync(provider, oldGeneration, CancellationToken.None);

        var renewed = await coordinator.EnsureSessionAsync(provider,
            (_, _) => throw new InvalidOperationException("usable session must not bootstrap"),
            (current, _) => Task.FromResult(new ZarzSignedSession
            {
                InstallId = current.InstallId,
                SessionId = "refreshed-session",
                SessionSecret = "refreshed-secret",
                ExpiresAt = _clock.UtcNow.AddHours(3)
            }), CancellationToken.None);

        Assert.True(renewed.IsUsableAt(_clock.UtcNow));
        Assert.Null((await coordinator.GetStatusAsync(provider, CancellationToken.None))
            .DownloadEntitlementConfirmedAtUtc);
        Assert.Null(ReadSession(provider)!.DownloadEntitlementConfirmedAtUtc);
        await coordinator.ConfirmDownloadEntitlementAsync(provider, oldGeneration, CancellationToken.None);
        Assert.Null(ReadSession(provider)!.DownloadEntitlementConfirmedAtUtc);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task RefreshWithUnchangedCredentialsStillInvalidatesPriorTicketEntitlement(string provider)
    {
        Seed(provider, UsableSession(_clock.UtcNow.AddMinutes(20)));
        var coordinator = NewCoordinator();
        await coordinator.RegisterScopeAsync(Options(provider), CancellationToken.None);
        var oldGeneration = ReadSession(provider)!;
        await coordinator.ConfirmDownloadEntitlementAsync(provider, oldGeneration, CancellationToken.None);

        var renewed = await coordinator.EnsureSessionAsync(provider,
            (_, _) => throw new InvalidOperationException("usable session must not bootstrap"),
            (current, _) => Task.FromResult(new ZarzSignedSession
            {
                InstallId = current.InstallId,
                SessionId = current.SessionId,
                SessionSecret = current.SessionSecret,
                ExpiresAt = _clock.UtcNow.AddHours(3)
            }), CancellationToken.None);

        // Same credentials keep the generation, so only the gateway-confirmation fence can
        // reject the snapshot captured before the refresh.
        Assert.Equal(oldGeneration.Generation, renewed.Generation);
        Assert.NotNull(renewed.GatewayConfirmedAtUtc);
        Assert.Null(ReadSession(provider)!.DownloadEntitlementConfirmedAtUtc);
        await coordinator.ConfirmDownloadEntitlementAsync(provider, oldGeneration, CancellationToken.None);
        Assert.Null(ReadSession(provider)!.DownloadEntitlementConfirmedAtUtc);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task RefreshRejectedAfterInvalidation_DoesNotReturnOldUsableCredentials(string provider)
    {
        var observed = UsableSession(_clock.UtcNow.AddMinutes(30));
        Seed(provider, observed);
        var coordinator = NewCoordinator();
        var gatewayInvalid = """{"origin":"gateway","code":"SESSION_INVALID","action":"bootstrap_session"}""";

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await coordinator.EnsureSessionAsync(
                provider,
                (current, token) => Task.FromResult(new ZarzSessionBootstrapResult(current!, null)),
                async (current, token) =>
                {
                    await coordinator.ProcessResponseAsync(
                        provider, current, HttpStatusCode.Unauthorized, gatewayInvalid, token);
                    // A late callback that ignores invalidation and returns its captured snapshot.
                    return current.Copy();
                },
                CancellationToken.None));

        Assert.Contains("verification is required", error.Message, StringComparison.OrdinalIgnoreCase);
        var persisted = ReadSession(provider);
        Assert.NotNull(persisted);
        Assert.False(persisted!.IsUsableAt(_clock.UtcNow));
        Assert.Equal(1, persisted.InvalidationVersion);
        // Canonical SESSION_INVALID clears the credentials; the stale callback may not restore them.
        Assert.Equal(string.Empty, persisted.SessionId);
        Assert.Equal(string.Empty, persisted.SessionSecret);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task RefreshTransientFailure_AfterLeaseCrossesExpiry_PreservesTransientAndDoesNotBootstrap(string provider)
    {
        Seed(provider, UsableSession(_clock.UtcNow.AddMinutes(20)));
        var coordinator = NewCoordinator();
        await coordinator.RegisterScopeAsync(Options(provider), CancellationToken.None);
        var bootstrapCalls = 0;

        var error = await Assert.ThrowsAsync<HttpRequestException>(async () =>
            await coordinator.EnsureSessionAsync(
                provider,
                (current, token) =>
                {
                    bootstrapCalls++;
                    return Task.FromResult(new ZarzSessionBootstrapResult(
                        UsableSession(_clock.UtcNow.AddHours(2)), null));
                },
                (current, token) =>
                {
                    // The lease crosses expiry while the transient refresh is in flight.
                    _clock.Advance(TimeSpan.FromMinutes(31));
                    throw new HttpRequestException(
                        "session refresh failed with HTTP 429: rate limited", null, HttpStatusCode.TooManyRequests);
                },
                CancellationToken.None));

        Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode);
        Assert.DoesNotContain("verification is required", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, bootstrapCalls);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task RequestAuthenticationInvalid_LeavesSavedSessionUntouched(string provider)
    {
        // Published behaviour (v0.1.30.1-pre): REQUEST_AUTH_INVALID returns its disposition
        // without mutating the saved generation — credentials, expiry and block state are
        // exactly as seeded, and status/readiness keep reporting the session usable.
        Seed(provider, UsableSession(_clock.UtcNow.AddHours(2)));
        var coordinator = NewCoordinator();
        await coordinator.RegisterScopeAsync(Options(provider), CancellationToken.None);
        var requestSession = ReadSession(provider)!;
        Assert.True(requestSession.IsUsableAt(_clock.UtcNow));

        var disposition = await coordinator.ProcessResponseAsync(
            provider, requestSession, HttpStatusCode.Forbidden,
            """{"origin":"gateway","code":"REQUEST_AUTH_INVALID","action":""}""",
            CancellationToken.None);

        Assert.Equal(ZarzResponseDisposition.RequestAuthenticationInvalid, disposition);
        var persisted = ReadSession(provider)!;
        Assert.Equal(requestSession.SessionId, persisted.SessionId);
        Assert.Equal(requestSession.SessionSecret, persisted.SessionSecret);
        Assert.Equal(requestSession.ExpiresAt, persisted.ExpiresAt);
        Assert.False(persisted.IsBlocked);
        Assert.Null(persisted.BlockedGeneration);
        Assert.Null(persisted.BlockedReason);
        Assert.True(await coordinator.PeekUsableSessionAsync(provider, CancellationToken.None));
        var status = await coordinator.GetStatusAsync(provider, CancellationToken.None);
        Assert.True(status.Authenticated);
        Assert.Equal("verified", status.Status);
        Assert.Null(status.DownloadEntitlementConfirmedAtUtc);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task CanonicalRejections_PersistWhyTheGenerationIsBlocked(string provider)
    {
        Seed(provider, UsableSession(_clock.UtcNow.AddHours(2)));
        var coordinator = NewCoordinator();
        await coordinator.RegisterScopeAsync(Options(provider), CancellationToken.None);
        var requestSession = ReadSession(provider)!;

        var disposition = await coordinator.ProcessResponseAsync(
            provider, requestSession, HttpStatusCode.PreconditionRequired,
            """{"origin":"gateway","code":"VERIFY_REQUIRED","action":"verify"}""",
            CancellationToken.None);

        Assert.Equal(ZarzResponseDisposition.VerificationRequired, disposition);
        var blocked = ReadSession(provider)!;
        Assert.True(blocked.IsBlocked);
        Assert.Equal(ZarzSignedSessionContract.BlockedReasonVerification, blocked.BlockedReason);

        // A late request-auth rejection must not weaken or replace the verification block:
        // the published path returns before any session mutation.
        disposition = await coordinator.ProcessResponseAsync(
            provider, ReadSession(provider)!, HttpStatusCode.Forbidden,
            """{"origin":"gateway","code":"REQUEST_AUTH_INVALID","action":""}""",
            CancellationToken.None, "download");

        Assert.Equal(ZarzResponseDisposition.RequestAuthenticationInvalid, disposition);
        var blockedAgain = ReadSession(provider)!;
        Assert.True(blockedAgain.IsBlocked);
        Assert.Equal(ZarzSignedSessionContract.BlockedReasonVerification, blockedAgain.BlockedReason);

        // On an unblocked generation a request-auth rejection likewise leaves the saved
        // credentials and block state untouched.
        Seed(provider, UsableSession(_clock.UtcNow.AddHours(2)));
        var unblockedId = ReadSession(provider)!.SessionId;
        disposition = await coordinator.ProcessResponseAsync(
            provider, ReadSession(provider)!, HttpStatusCode.Forbidden,
            """{"origin":"gateway","code":"REQUEST_AUTH_INVALID","action":""}""",
            CancellationToken.None, "download");

        Assert.Equal(ZarzResponseDisposition.RequestAuthenticationInvalid, disposition);
        var untouched = ReadSession(provider)!;
        Assert.True(untouched.HasCredentials);
        Assert.Equal(unblockedId, untouched.SessionId);
        Assert.False(untouched.IsBlocked);
        Assert.Null(untouched.BlockedGeneration);
        Assert.Null(untouched.BlockedReason);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task LateSessionInvalid_ClearsBlockedGeneration(string provider)
    {
        var blocked = UsableSession(_clock.UtcNow.AddHours(-1));
        blocked.Generation = 4;
        blocked.BlockedGeneration = 4;
        blocked.BlockedReason = ZarzSignedSessionContract.BlockedReasonVerification;
        Seed(provider, blocked);
        var coordinator = NewCoordinator();
        await coordinator.RegisterScopeAsync(Options(provider), CancellationToken.None);

        var disposition = await coordinator.ProcessResponseAsync(
            provider, ReadSession(provider)!, HttpStatusCode.Unauthorized,
            """{"origin":"gateway","code":"SESSION_INVALID","action":"bootstrap_session"}""",
            CancellationToken.None, "ticket");

        Assert.Equal(ZarzResponseDisposition.SessionInvalid, disposition);
        var persisted = ReadSession(provider)!;
        Assert.False(persisted.HasCredentials);
        Assert.Null(persisted.BlockedGeneration);
        Assert.Null(persisted.BlockedReason);

        // A recoverable (request-auth) block is likewise cleared by a definitive invalidation,
        // so automatic bootstrap can recover it without user interaction.
        var recoverable = UsableSession(_clock.UtcNow.AddHours(-1));
        recoverable.Generation = 5;
        recoverable.BlockedGeneration = 5;
        recoverable.BlockedReason = ZarzSignedSessionContract.BlockedReasonRequestAuth;
        Seed(provider, recoverable);

        disposition = await coordinator.ProcessResponseAsync(
            provider, ReadSession(provider)!, HttpStatusCode.Unauthorized,
            """{"origin":"gateway","code":"SESSION_INVALID","action":"bootstrap_session"}""",
            CancellationToken.None, "ticket");

        Assert.Equal(ZarzResponseDisposition.SessionInvalid, disposition);
        var cleared = ReadSession(provider)!;
        Assert.False(cleared.HasCredentials);
        Assert.Null(cleared.BlockedGeneration);
        Assert.Null(cleared.BlockedReason);
    }

    [Fact]
    public async Task RejectionLog_IsSanitizedAndNamesStageStatusAndContract()
    {
        // The invalidation record is the diagnostic of record for "why did my session stop
        // being verified": it names provider, stage, status and structured code without ever
        // carrying a secret, ticket or response body.
        Seed("amazon", UsableSession(_clock.UtcNow.AddHours(2)));
        var logger = new CapturingLogger();
        var coordinator = new ZarzSignedSessionCoordinator(logger, _clock);
        await coordinator.RegisterScopeAsync(Options("amazon"), CancellationToken.None);

        await coordinator.ProcessResponseAsync(
            "amazon", ReadSession("amazon")!, HttpStatusCode.Unauthorized,
            """{"origin":"gateway","code":"SESSION_INVALID","action":"bootstrap_session","detail":"leak-me"}""",
            CancellationToken.None, "ticket");

        var entry = Assert.Single(logger.Messages);
        Assert.Contains("amazon", entry, StringComparison.Ordinal);
        Assert.Contains("ticket", entry, StringComparison.Ordinal);
        Assert.Contains("401", entry, StringComparison.Ordinal);
        Assert.Contains("SESSION_INVALID", entry, StringComparison.Ordinal);
        Assert.Contains("bootstrap_session", entry, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-fixture", entry, StringComparison.Ordinal);
        Assert.DoesNotContain("leak-me", entry, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task RefreshSuccess_LogsOutcomeWithoutCredentials(string provider)
    {
        Seed(provider, UsableSession(_clock.UtcNow.AddMinutes(20)));
        var logger = new CapturingLogger();
        var coordinator = new ZarzSignedSessionCoordinator(logger, _clock);
        await coordinator.RegisterScopeAsync(Options(provider), CancellationToken.None);
        logger.Messages.Clear();

        var renewed = await coordinator.EnsureSessionAsync(provider,
            (_, _) => throw new InvalidOperationException("refresh due session must not bootstrap"),
            (current, _) => Task.FromResult(new ZarzSignedSession
            {
                InstallId = current.InstallId,
                SessionId = "session-refreshed-fixture",
                SessionSecret = "secret-refreshed-fixture",
                ExpiresAt = _clock.UtcNow.AddHours(3)
            }), CancellationToken.None);

        Assert.True(renewed.IsUsableAt(_clock.UtcNow));
        var joined = string.Join("\n", logger.Messages);
        Assert.Contains(provider, joined, StringComparison.Ordinal);
        Assert.Contains("refresh", joined, StringComparison.Ordinal);
        Assert.Contains("succeeded", joined, StringComparison.Ordinal);
        Assert.Contains("stage=refresh", joined, StringComparison.Ordinal);
        Assert.Contains("outcome=succeeded", joined, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-fixture", joined, StringComparison.Ordinal);
        Assert.DoesNotContain("session-fixture", joined, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-refreshed-fixture", joined, StringComparison.Ordinal);
        Assert.DoesNotContain("session-refreshed-fixture", joined, StringComparison.Ordinal);
        Assert.DoesNotContain("install-fixture", joined, StringComparison.Ordinal);
        Assert.DoesNotContain("grant-fixture", joined, StringComparison.Ordinal);
        Assert.DoesNotContain("ticket-fixture", joined, StringComparison.Ordinal);
        Assert.DoesNotContain("verify.example", joined, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task BootstrapChallenge_LogsVerificationOutcomeWithoutChallengeMaterial(string provider)
    {
        var logger = new CapturingLogger();
        var coordinator = new ZarzSignedSessionCoordinator(logger, _clock);
        const string verificationUrl =
            "https://verify.example/challenge?grant=grant-fixture-secret&ticket=ticket-fixture-value";

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            coordinator.EnsureSessionAsync(provider,
                (_, _) => Task.FromResult(new ZarzSessionBootstrapResult(
                    new ZarzSignedSession
                    {
                        InstallId = "install-fixture",
                        SessionId = "session-fixture",
                        SessionSecret = "secret-fixture",
                        ExpiresAt = _clock.UtcNow.AddHours(-1)
                    },
                    verificationUrl)),
                CancellationToken.None));

        Assert.Contains("verification is required", error.Message, StringComparison.OrdinalIgnoreCase);
        var joined = string.Join("\n", logger.Messages);
        Assert.Contains(provider, joined, StringComparison.Ordinal);
        Assert.Contains("bootstrap", joined, StringComparison.Ordinal);
        Assert.Contains("challenge", joined, StringComparison.Ordinal);
        Assert.Contains("stage=bootstrap", joined, StringComparison.Ordinal);
        Assert.Contains("outcome=challenge", joined, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-fixture", joined, StringComparison.Ordinal);
        Assert.DoesNotContain("session-fixture", joined, StringComparison.Ordinal);
        Assert.DoesNotContain("install-fixture", joined, StringComparison.Ordinal);
        Assert.DoesNotContain("grant-fixture-secret", joined, StringComparison.Ordinal);
        Assert.DoesNotContain("ticket-fixture-value", joined, StringComparison.Ordinal);
        Assert.DoesNotContain(verificationUrl, joined, StringComparison.Ordinal);
        Assert.DoesNotContain("verify.example", joined, StringComparison.Ordinal);
    }

    private sealed class CapturingLogger : ILogger<ZarzSignedSessionCoordinator>
    {
        public List<string> Messages { get; } = new();

        IDisposable ILogger.BeginScope<TState>(TState state) => null!;

        bool ILogger.IsEnabled(LogLevel logLevel) => true;

        void ILogger.Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            // Exception text is included on purpose: a regression that logs the exception
            // object would leak raw gateway bodies through ToString().
            => Messages.Add(exception is null
                ? formatter(state, exception)
                : formatter(state, exception) + "\n" + exception);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task BootstrapFailure_DoesNotLogRawGatewayBody(string provider)
    {
        Seed(provider, UsableSession(_clock.UtcNow.AddMinutes(-30)));
        var logger = new CapturingLogger();
        var coordinator = new ZarzSignedSessionCoordinator(logger, _clock);

        await Assert.ThrowsAsync<InvalidOperationException>(() => coordinator.EnsureSessionAsync(
            provider,
            (_, _) => throw new InvalidOperationException(
                "bootstrap failed with HTTP 503: {\"error\":\"fixture-gateway-secret\"}"),
            CancellationToken.None));

        var joined = string.Join("\n", logger.Messages);
        Assert.Contains("stage=bootstrap", joined, StringComparison.Ordinal);
        Assert.Contains("outcome=failed", joined, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-gateway-secret", joined, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task RefreshContinuation_DoesNotLogRawGatewayBody(string provider)
    {
        Seed(provider, UsableSession(_clock.UtcNow.AddMinutes(30)));
        var logger = new CapturingLogger();
        var coordinator = new ZarzSignedSessionCoordinator(logger, _clock);

        var session = await coordinator.EnsureSessionAsync(
            provider,
            (_, _) => throw new InvalidOperationException("must not bootstrap"),
            (_, _) => throw new HttpRequestException(
                "refresh failed with HTTP 401: {\"error\":\"fixture-gateway-secret\"}",
                null,
                HttpStatusCode.Unauthorized),
            CancellationToken.None);

        Assert.True(session.IsUsableAt(_clock.UtcNow));
        var joined = string.Join("\n", logger.Messages);
        Assert.Contains("failed_continuing_current_lease", joined, StringComparison.Ordinal);
        Assert.Contains("failureType=HttpRequestException", joined, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-gateway-secret", joined, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task RefreshResponseWithoutExpiry_RetainsSavedExpiryAndAcceptsReturnedCredentials(string provider)
    {
        // Requested pre-acb190bae contract: a successful response can rotate the
        // credentials without replacing the saved expiration boundary.
        Seed(provider, UsableSession(_clock.UtcNow.AddHours(2)));
        var coordinator = NewCoordinator();
        await coordinator.RegisterScopeAsync(Options(provider), CancellationToken.None);
        var handler = new FixedJsonHandler("""{"session_id":"session-refreshed","session_secret":"secret-refreshed"}""");
        var client = new ZarzSessionClient(
            Options(provider),
            () => new HttpClient(handler, disposeHandler: false),
            coordinator);
        var current = ReadSession(provider)!;

        var refreshed = await client.RefreshSessionAsync(current.Copy(), CancellationToken.None);

        Assert.Equal(current.ExpiresAt, refreshed.ExpiresAt);
        Assert.Equal(current.InstallId, refreshed.InstallId);
        Assert.Equal("session-refreshed", refreshed.SessionId);
        Assert.Equal("secret-refreshed", refreshed.SessionSecret);
        Assert.Equal(current.SessionId, ReadSession(provider)!.SessionId);
        Assert.Equal(1, handler.Calls);
    }

    private sealed class FixedJsonHandler(string body) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            });
        }
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task ConcurrentRefresh_ExecutesOnce(string provider)
    {
        Seed(provider, UsableSession(_clock.UtcNow.AddMinutes(30)));
        var coordinator = NewCoordinator();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;

        var refresh = async (ZarzSignedSession current, CancellationToken token) =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            await release.Task.WaitAsync(token);
            var result = current.Copy();
            result.ExpiresAt = _clock.UtcNow.AddHours(2);
            return result;
        };

        var first = coordinator.EnsureSessionAsync(
            provider,
            (current, token) => Task.FromResult(new ZarzSessionBootstrapResult(current!, null)),
            refresh,
            CancellationToken.None);
        await started.Task;
        var others = new List<Task<ZarzSignedSession>>();
        for (var i = 0; i < 9; i++)
        {
            others.Add(coordinator.EnsureSessionAsync(
                provider,
                (current, token) => Task.FromResult(new ZarzSessionBootstrapResult(current!, null)),
                refresh,
                CancellationToken.None));
        }
        release.TrySetResult();
        var all = new List<Task<ZarzSignedSession>> { first };
        all.AddRange(others);
        var sessions = await Task.WhenAll(all);

        Assert.Equal(1, calls);
        Assert.All(sessions, session => Assert.Equal(_clock.UtcNow.AddHours(2), session.ExpiresAt));
        Assert.Equal(_clock.UtcNow.AddHours(2), ReadSession(provider)!.ExpiresAt);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task ConcurrentBootstrap_ExecutesOnce(string provider)
    {
        var coordinator = NewCoordinator();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;

        var bootstrap = async (ZarzSignedSession? current, CancellationToken token) =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            await release.Task.WaitAsync(token);
            return new ZarzSessionBootstrapResult(UsableSession(_clock.UtcNow.AddHours(2)), null);
        };

        var tasks = new List<Task<ZarzSignedSession>>();
        for (var i = 0; i < 10; i++)
        {
            tasks.Add(coordinator.EnsureSessionAsync(provider, bootstrap, CancellationToken.None));
        }
        await started.Task;
        release.TrySetResult();
        var sessions = await Task.WhenAll(tasks);

        Assert.Equal(1, calls);
        Assert.All(sessions, session => Assert.True(session.IsUsableAt(_clock.UtcNow)));
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task ConcurrentSameGrant_ExchangesOnce(string provider)
    {
        var blocked = UsableSession(_clock.UtcNow.AddHours(2));
        blocked.Generation = 3;
        blocked.BlockedGeneration = 3;
        Seed(provider, blocked);
        var coordinator = NewCoordinator();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;

        var exchange = async (ZarzSignedSession current, string grant, CancellationToken token) =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            await release.Task.WaitAsync(token);
            var result = current.Copy();
            result.SessionId = "session-after-grant";
            result.SessionSecret = "secret-after-grant";
            result.BlockedGeneration = null;
            result.Generation = 4;
            return result;
        };

        var tasks = new List<Task>();
        for (var i = 0; i < 6; i++)
        {
            tasks.Add(coordinator.CompleteVerificationAsync(provider, "grant-synthetic", exchange, CancellationToken.None));
        }
        await started.Task;
        release.TrySetResult();
        await Task.WhenAll(tasks);

        Assert.Equal(1, calls);
        var persisted = ReadSession(provider)!;
        Assert.Equal("session-after-grant", persisted.SessionId);
        Assert.False(persisted.IsBlocked);
        Assert.Equal(4, persisted.Generation);
    }

    [Fact]
    public async Task DifferentProviders_DoNotShareFlights()
    {
        var coordinator = NewCoordinator();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var bootstrap = async (ZarzSignedSession? current, CancellationToken token) =>
        {
            Interlocked.Increment(ref calls);
            if (calls == 2)
            {
                started.TrySetResult();
            }
            await release.Task.WaitAsync(token);
            return new ZarzSessionBootstrapResult(UsableSession(_clock.UtcNow.AddHours(2)), null);
        };

        var amazon = coordinator.EnsureSessionAsync("amazon", bootstrap, CancellationToken.None);
        var qobuz = coordinator.EnsureSessionAsync("qobuz", bootstrap, CancellationToken.None);
        await started.Task;
        release.TrySetResult();
        await Task.WhenAll(amazon, qobuz);

        Assert.Equal(2, calls);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task CanceledWaiter_DoesNotCancelOtherWaiters(string provider)
    {
        Seed(provider, UsableSession(_clock.UtcNow.AddMinutes(30)));
        var coordinator = NewCoordinator();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var canceled = new CancellationTokenSource();
        var refresh = async (ZarzSignedSession current, CancellationToken token) =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            await release.Task.WaitAsync(CancellationToken.None);
            var result = current.Copy();
            result.ExpiresAt = _clock.UtcNow.AddHours(2);
            return result;
        };
        var bootstrap = (ZarzSignedSession? current, CancellationToken token)
            => Task.FromResult(new ZarzSessionBootstrapResult(current ?? UsableSession(_clock.UtcNow.AddHours(2)), null));

        var first = coordinator.EnsureSessionAsync(provider, bootstrap, refresh, canceled.Token);
        await started.Task;
        var second = coordinator.EnsureSessionAsync(provider, bootstrap, refresh, CancellationToken.None);
        canceled.Cancel();
        release.TrySetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await first);
        var session = await second;
        Assert.Equal(1, calls);
        Assert.Equal(_clock.UtcNow.AddHours(2), session.ExpiresAt);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task LateRefreshCannotUndoInvalidation(string provider)
    {
        Seed(provider, UsableSession(_clock.UtcNow.AddMinutes(30)));
        var coordinator = NewCoordinator();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callback = async (ZarzSignedSession current, CancellationToken token) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(CancellationToken.None);
            // Ignore cancellation and return the captured credential snapshot.
            return current.Copy();
        };
        var task = coordinator.EnsureSessionAsync(
            provider,
            (current, token) => Task.FromResult(new ZarzSessionBootstrapResult(current!, null)),
            callback,
            CancellationToken.None);
        await started.Task;

        var invalid = """{"origin":"gateway","code":"SESSION_INVALID","action":"bootstrap_session"}""";
        var seed = ReadSession(provider)!;
        await coordinator.ProcessResponseAsync(provider, seed, HttpStatusCode.Unauthorized, invalid, CancellationToken.None);
        release.TrySetResult();

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await task);
        Assert.False(ReadSession(provider)!.IsUsableAt(_clock.UtcNow));
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task OldBootstrapCannotReplaceNewCredentials(string provider)
    {
        var coordinator = NewCoordinator();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bootstrap = async (ZarzSignedSession? current, CancellationToken token) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(CancellationToken.None);
            return new ZarzSessionBootstrapResult(UsableSession(_clock.UtcNow.AddHours(2)), null);
        };
        var task = coordinator.EnsureSessionAsync(provider, bootstrap, CancellationToken.None);
        await started.Task;

        var newer = UsableSession(_clock.UtcNow.AddHours(3));
        newer.SessionId = "session-newer";
        newer.SessionSecret = "secret-newer";
        Seed(provider, newer);
        release.TrySetResult();

        var returned = await task;
        Assert.Equal("session-newer", returned.SessionId);
        Assert.Equal("session-newer", ReadSession(provider)!.SessionId);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task AbandonedStageCannotPublishAfterTimeout(string provider)
    {
        var coordinator = NewCoordinator();
        var error = await Assert.ThrowsAsync<TimeoutException>(async () => await coordinator.EnsureSessionAsync(
            provider,
            (current, token) => throw new TimeoutException("stage abandoned before publishing"),
            CancellationToken.None));

        Assert.Contains("abandoned", error.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(SessionPath(provider)));
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task NetworkStage_DoesNotHoldTheProviderGate(string provider)
    {
        var coordinator = NewCoordinator();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bootstrap = async (ZarzSignedSession? current, CancellationToken token) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(token);
            return new ZarzSessionBootstrapResult(UsableSession(_clock.UtcNow.AddHours(2)), null);
        };

        var task = coordinator.EnsureSessionAsync(provider, bootstrap, CancellationToken.None);
        await started.Task;
        using var gateProbe = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        // If the network callback held the gate, this live status read could not finish.
        Assert.False(await coordinator.HasUsableSessionAsync(provider, gateProbe.Token));
        release.TrySetResult();
        Assert.True((await task).IsUsableAt(_clock.UtcNow));
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task LegacyReopen_PreservesInstallIdAndServerExpiry(string provider)
    {
        var expires = DateTimeOffset.Parse("2099-01-02T03:04:05Z");
        var legacy = new
        {
            InstallId = "install-legacy",
            SessionId = "session-legacy",
            SessionSecret = "secret-legacy",
            ExpiresAt = expires,
            Generation = 2
        };
        var path = SessionPath(provider);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(legacy));

        var coordinator = NewCoordinator();
        await coordinator.RegisterScopeAsync(Options(provider), CancellationToken.None);

        var reloaded = ReadSession(provider)!;
        Assert.Equal("install-legacy", reloaded.InstallId);
        Assert.Equal(expires, reloaded.ExpiresAt);
        Assert.Equal(2, reloaded.Generation);
        Assert.False(string.IsNullOrEmpty(reloaded.ScopeFingerprint));
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task LegacyCredentials_AreNotMigratedToADifferentScope(string provider)
    {
        Seed(provider, UsableSession(_clock.UtcNow.AddHours(2)));
        var coordinator = NewCoordinator();
        var options = Options(provider) with { AppVersion = "amzn@9.9.9" };

        await coordinator.RegisterScopeAsync(options, CancellationToken.None);

        var stored = ReadSession(provider)!;
        Assert.False(string.IsNullOrEmpty(stored.ScopeFingerprint));
        Assert.False(stored.HasCredentials);
        Assert.False(stored.IsUsableAt(_clock.UtcNow));
        Assert.Equal("install-fixture", stored.InstallId);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task UnknownExpiry_RemainsUsableWithoutAScheduledRenewal(string provider)
    {
        var session = UsableSession(null);
        Seed(provider, session);
        var coordinator = NewCoordinator();

        Assert.True(await coordinator.HasUsableSessionAsync(provider, CancellationToken.None));
        var returned = await coordinator.EnsureSessionAsync(
            provider,
            (current, token) => throw new InvalidOperationException("must not bootstrap"),
            (current, token) => throw new InvalidOperationException("must not refresh"),
            CancellationToken.None);
        Assert.Null(returned.ExpiresAt);
    }

    [Theory]
    [MemberData(nameof(Providers))]
    public async Task SessionFile_IsPrivateOnLinux(string provider)
    {
        Seed(provider, UsableSession(_clock.UtcNow.AddHours(2)));
        await NewCoordinator().RegisterScopeAsync(Options(provider), CancellationToken.None);
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(SessionPath(provider));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
        }
    }

    [Theory]
    [InlineData(0, false, false)]
    [InlineData(1, true, true)]
    [InlineData(3599, true, true)]
    [InlineData(3600, true, true)]
    [InlineData(3601, true, false)]
    public void ExpiryBoundaries_FollowTheServerTimestamp(int secondsFromExpiry, bool usable, bool refreshDue)
    {
        var session = UsableSession(_clock.UtcNow.AddSeconds(secondsFromExpiry));
        Assert.Equal(usable, session.IsUsableAt(_clock.UtcNow));
        Assert.Equal(refreshDue, session.NeedsRefreshAt(_clock.UtcNow));
    }

    private ZarzSignedSessionCoordinator NewCoordinator()
        => new(NullLogger<ZarzSignedSessionCoordinator>.Instance, _clock);

    private static ZarzSignedSession UsableSession(DateTimeOffset? expiresAt)
        => new()
        {
            InstallId = "install-fixture",
            SessionId = "session-fixture",
            SessionSecret = "secret-fixture",
            ExpiresAt = expiresAt
        };

    private static ZarzSessionClientOptions Options(string provider)
        => new(provider, char.ToUpperInvariant(provider[0]) + provider[1..],
            provider switch
            {
                "amazon" => "amzn@2.2.0",
                "qobuz" => "qobuz-web@1.1.0",
                _ => "tidal-web@1.1.0"
            },
            "https://api.zarz.moe/v2",
            provider switch
            {
                "amazon" => "/dl/amazeamazeamaze",
                "qobuz" => "/dl/qbz",
                _ => "/dl/tid"
            },
            provider switch
            {
                "amazon" => "amazeamazeamaze",
                "qobuz" => "qbz",
                _ => "tid"
            },
            ZarzSignedSessionContract.BuildBootstrapQuery,
            ZarzSignedSessionContract.ResolveVerificationUrl,
            ZarzSignedSessionContract.ExchangeGrantAsync,
            ZarzSignedSessionContract.RefreshPath);

    private string SessionPath(string provider)
        => Path.Join(_root, provider, "zarz-signed-session.json");

    private void Seed(string provider, ZarzSignedSession session)
    {
        var path = SessionPath(provider);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(session));
    }

    private ZarzSignedSession? ReadSession(string provider)
    {
        var path = SessionPath(provider);
        return File.Exists(path)
            ? JsonSerializer.Deserialize<ZarzSignedSession>(File.ReadAllText(path))
            : null;
    }

    private sealed class FakeClock(DateTimeOffset utcNow) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; private set; } = utcNow;

        public void Advance(TimeSpan duration) => UtcNow = UtcNow.Add(duration);

        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private sealed class VerificationRecoveryHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            var exchange = request.RequestUri!.AbsolutePath.EndsWith("/session/exchange", StringComparison.Ordinal);
            Assert.True(exchange || request.RequestUri.AbsolutePath.EndsWith("/bootstrap", StringComparison.Ordinal));
            return Task.FromResult(new HttpResponseMessage(
                exchange ? HttpStatusCode.OK : HttpStatusCode.PreconditionRequired)
            {
                Content = new StringContent(exchange
                    ? """{"session_id":"session-verified","session_secret":"secret-verified","expires_at":"2099-01-01T00:00:00Z"}"""
                    : """{"origin":"gateway","code":"VERIFY_REQUIRED","action":"verify","challenge_id":"private-challenge","session_secret":"private-secret"}""")
            });
        }
    }
}
