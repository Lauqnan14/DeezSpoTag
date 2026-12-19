using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Download.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// The gateway answers transient 503 "Temporarily busy" under load. Bootstrap must
/// retry those (bounded) instead of surfacing a verification failure, and must still
/// fail with the gateway's message once retries are exhausted.
/// </summary>
public sealed class ZarzBootstrapRetryTest
{
    [Theory]
    [InlineData(HttpStatusCode.OK, false)]
    [InlineData(HttpStatusCode.PreconditionRequired, false)]
    [InlineData(HttpStatusCode.OK, true)]
    [InlineData(HttpStatusCode.PreconditionRequired, true)]
    public async Task Bootstrap_BackgroundChallengeWithoutCallback_PreservesHistoricalSuccessfulCredentials(
        HttpStatusCode status, bool hasCredentials)
    {
        var credentials = hasCredentials ? ",\"session_id\":\"fixture-id\",\"session_secret\":\"fixture-secret\"" : "";
        var handler = new QueueHandler(Json(
            $$"""{"origin":"gateway","code":"VERIFY_REQUIRED","action":"verify","challenge_id":"private-challenge"{{credentials}}}""",
            status));
        var result = await CreateClient(handler).BootstrapSessionAsync(
            new ZarzSignedSession { InstallId = "existing-install" }, null, CancellationToken.None);

        var accepted = status == HttpStatusCode.OK && hasCredentials;
        Assert.Equal(accepted, result.Session.IsUsable);
        Assert.Equal("existing-install", result.Session.InstallId);
        Assert.Equal(accepted ? "fixture-id" : "", result.Session.SessionId);
        Assert.Equal(accepted ? "fixture-secret" : "", result.Session.SessionSecret);
        Assert.Null(result.Session.ExpiresAt);
        Assert.Null(result.VerificationUrl);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData("auth_url")]
    [InlineData("challenge_url")]
    public async Task Bootstrap_BackgroundUsesExplicitChallengeUrlWhenIdAlsoPresent(string urlField)
    {
        var handler = new QueueHandler(Json(
            $$"""{"origin":"gateway","code":"VERIFY_REQUIRED","action":"verify","challenge_id":"chl_fixture","{{urlField}}":"https://auth.example/challenge"}""",
            HttpStatusCode.PreconditionRequired));
        var result = await CreateClient(handler).BootstrapSessionAsync(null, null, CancellationToken.None);

        Assert.Equal("https://auth.example/challenge", result.VerificationUrl);
        Assert.False(result.Session.IsUsable);
    }

    [Fact]
    public async Task Bootstrap_VerificationResponseNeverAcceptsCredentialFieldsAsVerified()
    {
        var handler = new QueueHandler(Json(
            """{"origin":"gateway","code":"VERIFY_REQUIRED","action":"verify","challenge_id":"chl_fixture","session_id":"untrusted-id","session_secret":"private-secret","expires_at":"2099-01-01T00:00:00Z"}""",
            HttpStatusCode.PreconditionRequired));
        var result = await CreateClient(handler).BootstrapSessionAsync(null, null, CancellationToken.None);

        Assert.False(result.Session.IsUsable);
        Assert.Empty(result.Session.SessionSecret);
        Assert.Null(result.VerificationUrl);
    }

    [Fact]
    public async Task Bootstrap_VerificationResponseWithoutChallenge_FailsWithSanitizedShape()
    {
        var handler = new QueueHandler(Json(
            """{"origin":"gateway","code":"VERIFY_REQUIRED","action":"verify","session_secret":"private-secret"}""",
            HttpStatusCode.PreconditionRequired));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CreateClient(handler).BootstrapSessionAsync(null, null, CancellationToken.None));

        Assert.Contains("did not return a verification challenge", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("private-secret", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Bootstrap_InteractiveRecoveryUsesAppCallbackInsteadOfExplicitUrl()
    {
        var handler = new QueueHandler(Json(
            """{"origin":"gateway","code":"VERIFY_REQUIRED","action":"verify","challenge_id":"chl_fixture","auth_url":"https://other.example/mobile-callback"}""",
            HttpStatusCode.PreconditionRequired));
        var result = await CreateClient(handler).BootstrapSessionAsync(
            new ZarzSignedSession { InstallId = "existing-install" }, "https://app.example", CancellationToken.None);

        Assert.Contains("/challenge?id=chl_fixture", result.VerificationUrl, StringComparison.Ordinal);
        Assert.Contains("cb=https%3A%2F%2Fapp.example%2Fapi%2Fpublic-download%2Fsession-grant", result.VerificationUrl, StringComparison.Ordinal);
        Assert.DoesNotContain("other.example", result.VerificationUrl, StringComparison.Ordinal);
        Assert.Contains("state%3Dexisting-install", result.VerificationUrl, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Bootstrap_RetriesTransient503_ThenSucceeds()
    {
        var handler = new QueueHandler(
            Busy(),
            Json("""{"challenge_id":"chl_fixture","server_nonce":"nonce","expires_in":300,"turnstile_site_key":"key"}"""));
        var client = CreateClient(handler);

        var result = await client.BootstrapSessionAsync(
            null, "https://app.example", CancellationToken.None);

        Assert.Equal(2, handler.Calls);
        Assert.NotNull(result.VerificationUrl);
        Assert.Contains("/challenge?id=chl_fixture", result.VerificationUrl, StringComparison.Ordinal);
        Assert.Contains("cb=https%3A%2F%2Fapp.example%2Fapi%2Fpublic-download%2Fsession-grant", result.VerificationUrl, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Bootstrap_ExhaustsRetries_ThenThrowsGatewayFailure()
    {
        var handler = new QueueHandler(Busy(), Busy(), Busy(), Busy());
        var client = CreateClient(handler);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.BootstrapSessionAsync(null, "https://app.example", CancellationToken.None));

        Assert.Equal(3, handler.Calls);
        Assert.Contains("503", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Temporarily busy", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Bootstrap_CredentialsWithoutExpiryAndNoChallenge_PreservesUnknownExpiry()
    {
        // Restore the pre-acb190bae contract: omitted expiry is unknown, not an
        // invented local expiration or a reason to discard issued credentials.
        var handler = new QueueHandler(
            Json("""{"session_id":"session-noexpiry","session_secret":"secret-noexpiry"}"""));
        var client = CreateClient(handler);

        var result = await client.BootstrapSessionAsync(null, "https://app.example", CancellationToken.None);

        Assert.Equal("session-noexpiry", result.Session.SessionId);
        Assert.Equal("secret-noexpiry", result.Session.SessionSecret);
        Assert.True(result.Session.IsUsable);
        Assert.Null(result.Session.ExpiresAt);
        Assert.Null(result.VerificationUrl);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Bootstrap_CredentialsWithoutExpiryWithChallenge_PreservesIssuedCredentialsAndChallenge()
    {
        var handler = new QueueHandler(
            Json("""{"session_id":"session-noexpiry","session_secret":"secret-noexpiry","challenge_id":"chl_fixture"}"""));
        var client = CreateClient(handler);

        var result = await client.BootstrapSessionAsync(
            null, "https://app.example", CancellationToken.None);

        Assert.NotNull(result.VerificationUrl);
        Assert.Contains("/challenge?id=chl_fixture", result.VerificationUrl, StringComparison.Ordinal);
        Assert.Equal("session-noexpiry", result.Session.SessionId);
        Assert.Equal("secret-noexpiry", result.Session.SessionSecret);
        Assert.True(result.Session.IsUsable);
        Assert.Null(result.Session.ExpiresAt);
        Assert.False(string.IsNullOrWhiteSpace(result.Session.InstallId));
    }

    [Fact]
    public async Task Bootstrap_CredentialsWithExpiry_ReturnsUsableSession()
    {
        var handler = new QueueHandler(
            Json("""{"session_id":"session-ok","session_secret":"secret-ok","expires_at":"2099-01-01T00:00:00Z"}"""));
        var client = CreateClient(handler);

        var result = await client.BootstrapSessionAsync(
            null, "https://app.example", CancellationToken.None);

        Assert.Equal("session-ok", result.Session.SessionId);
        Assert.Null(result.VerificationUrl);
        Assert.Equal(DateTimeOffset.Parse("2099-01-01T00:00:00Z"), result.Session.ExpiresAt);
    }

    private static ZarzSessionClient CreateClient(HttpMessageHandler handler)
    {
        var options = new PublicApiDefinitionCatalog().Get("deezer").ToZarzOptions();
        var httpClient = new HttpClient(handler, disposeHandler: false);
        return new ZarzSessionClient(
            options,
            () => httpClient,
            new ZarzSignedSessionCoordinator(NullLogger<ZarzSignedSessionCoordinator>.Instance));
    }

    private static HttpResponseMessage Busy()
        => Json("""{"error":"Temporarily busy"}""", HttpStatusCode.ServiceUnavailable);

    private static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class QueueHandler(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses = new(responses);
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(_responses.Count > 0
                ? _responses.Dequeue()
                : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("""{"error":"Temporarily busy"}""", Encoding.UTF8, "application/json")
                });
        }
    }
}
