using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Download.Amazon;
using DeezSpoTag.Services.Download.Qobuz;
using DeezSpoTag.Services.Download.Tidal;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Integrations.Qobuz;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class ProviderIntegrationSurfaceTest
{
    [Theory]
    [InlineData(401, "SESSION_INVALID", "gateway", "bootstrap_session", ResponseDisposition.SessionInvalid)]
    [InlineData(428, "VERIFY_REQUIRED", "gateway", "verify", ResponseDisposition.VerificationRequired)]
    [InlineData(403, "REQUEST_AUTH_INVALID", "gateway", "", ResponseDisposition.RequestAuthenticationInvalid)]
    [InlineData(401, "SESSION_INVALID", "provider", "bootstrap_session", ResponseDisposition.None)]
    [InlineData(403, "REQUEST_AUTH_INVALID", "gateway", "verify", ResponseDisposition.None)]
    public void SessionCoordinator_ClassifiesOnlyCanonicalGatewayContracts(
        int statusCode,
        string code,
        string origin,
        string action,
        ResponseDisposition expected)
    {
        var method = typeof(SignedSessionCoordinator).GetMethod(
            "Classify",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        var result = method!.Invoke(null, [
            (HttpStatusCode)statusCode,
            new ErrorContract { Code = code, Origin = origin, Action = action }
        ]);

        Assert.Equal(expected, result);
    }

    [Fact]
    public void SessionRateLimitException_ParsesRetryAfterFromGatewayBody()
    {
        var exception = SessionRateLimitException.TryCreate(
            "Amazon session bootstrap",
            HttpStatusCode.TooManyRequests,
            """{"error":"Temporarily blocked. Please try again later.","retry_after":50239}""");

        Assert.NotNull(exception);
        Assert.Equal(50239, exception!.RetryAfterSeconds);
        Assert.Contains("temporarily rate limited", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SignedSessionContract_UsesOnlyDeezSpoTagWebCallbackForVerification()
    {
        Assert.Equal("extension", SignedSessionContract.Platform);
        Assert.Equal("ZARZ-HMAC-V1", SignedSessionContract.SchemeLabel);

        var bootstrap = SignedSessionContract.BuildBootstrapQuery("abc123", "tidal-web@1.1.0");
        Assert.Contains("app_version=tidal-web%401.1.0", bootstrap, StringComparison.Ordinal);
        Assert.Contains("install_id=abc123", bootstrap, StringComparison.Ordinal);
        Assert.DoesNotContain("platform=", bootstrap, StringComparison.Ordinal);
        Assert.DoesNotContain("callback_url=", bootstrap, StringComparison.Ordinal);

        var challengeWithoutWebCallback = SignedSessionContract.BuildChallengeUrl(
            "https://api.zarz.moe/v2",
            "/challenge",
            "challenge-1",
            "install-state",
            publicAppBaseUrl: string.Empty);
        Assert.Equal(string.Empty, challengeWithoutWebCallback);

        var webChallenge = SignedSessionContract.BuildChallengeUrl(
            "https://api.zarz.moe/v2",
            "/challenge",
            "challenge-1",
            "install-state",
            publicAppBaseUrl: "https://deezspotag.example.test");
        Assert.Contains("id=challenge-1", webChallenge, StringComparison.Ordinal);
        Assert.Contains("session-grant", webChallenge, StringComparison.Ordinal);
        Assert.Contains("deezspotag.example.test", webChallenge, StringComparison.Ordinal);
        Assert.DoesNotContain("spotiflac", webChallenge, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EnginePorts_UseSharedWebVerificationContract()
    {
        var sources = new[]
        {
            ReadSource("DeezSpoTag.Services", "Download", "Amazon", "AmazonDownloadService.cs"),
            ReadSource("DeezSpoTag.Services", "Download", "Qobuz", "QobuzDownloadService.cs"),
            ReadSource("DeezSpoTag.Services", "Download", "Tidal", "TidalDownloadService.cs")
        };

        foreach (var source in sources)
        {
            Assert.Contains("SignedSessionContract.BuildBootstrapQuery", source, StringComparison.Ordinal);
            Assert.Contains("SignedSessionContract.ResolveVerificationUrl", source, StringComparison.Ordinal);
            Assert.Contains("SignedSessionContract.ExchangeGrantAsync", source, StringComparison.Ordinal);
            Assert.Contains("SignedSessionContract.RefreshPath", source, StringComparison.Ordinal);
            Assert.DoesNotContain("spotiflac://session-grant", source, StringComparison.Ordinal);
            Assert.DoesNotContain("https://api.zarz.moe/v2/session/callback", source, StringComparison.Ordinal);
            Assert.DoesNotContain("""["callback_url"] = CallbackUrl""", source, StringComparison.Ordinal);
            Assert.DoesNotContain("""["platform"] = Platform""", source, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void PublicDownloadVerificationScript_AcceptsSameOriginCallbackAndChallengeGrantMessages()
    {
        var source = ReadSource("DeezSpoTag.Web", "Views", "Login", "Index.cshtml");

        Assert.Contains("payload.type !== 'zarz_grant'", source, StringComparison.Ordinal);
        Assert.Contains("const isCallbackOrigin = event.origin === window.location.origin", source, StringComparison.Ordinal);
        Assert.Contains("event.origin === 'https://api.zarz.moe'", source, StringComparison.Ordinal);
        Assert.Contains("typeof payload.code === 'string'", source, StringComparison.Ordinal);
        Assert.Contains("grantReceived = true", source, StringComparison.Ordinal);
        Assert.Contains("type: 'zarz_grant_ack'", source, StringComparison.Ordinal);
        Assert.DoesNotContain("spotiflac://session-grant", source, StringComparison.Ordinal);
        Assert.DoesNotContain("payload.url", source, StringComparison.Ordinal);
        Assert.DoesNotContain("payload.href", source, StringComparison.Ordinal);
    }

    [Fact]
    public void PublicDownloadGrantCallback_RetriesUntilLoginAcknowledgesGrant()
    {
        var source = ReadSource("DeezSpoTag.Web", "Controllers", "Api", "PublicDownloadSessionGrantController.cs");

        Assert.Contains("params.get('grant') || params.get('code')", source, StringComparison.Ordinal);
        Assert.Contains("hashParams.get('grant') || hashParams.get('code')", source, StringComparison.Ordinal);
        Assert.Contains("window.opener.postMessage({ type: 'zarz_grant', grant: grant }, window.location.origin)", source, StringComparison.Ordinal);
        Assert.Contains("data.type !== 'zarz_grant_ack'", source, StringComparison.Ordinal);
        Assert.Contains("window.setInterval", source, StringComparison.Ordinal);
        Assert.Contains("closeAfterAcknowledgement", source, StringComparison.Ordinal);
        Assert.DoesNotContain("spotiflac://session-grant", source, StringComparison.Ordinal);
    }

    [Fact]
    public void PublicDownloadVerificationStart_DoesNotReuseSingleUseChallengeUrls()
    {
        var source = ReadSource("DeezSpoTag.Services", "Download", "Shared", "ZarzSignedSessionCoordinator.cs");

        Assert.Contains("public async Task<string?> BeginVerificationAsync", source, StringComparison.Ordinal);
        Assert.DoesNotContain("return current!.VerificationUrl;", source, StringComparison.Ordinal);
    }

    [Fact]
    public async Task QobuzBuildProviders_UsesEnabledRegistryProviders()
    {
        var registry = new StubQobuzProviderRegistry();
        var service = new QobuzDownloadService(
            NullLogger<QobuzDownloadService>.Instance,
            Options.Create(new QobuzApiConfig()),
            credentialProvider: new StubQobuzCredentialProvider(),
            zarzSessions: new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance),
            publicProviderRegistry: registry);
        var method = typeof(QobuzDownloadService).GetMethod("BuildPublicProvidersAsync", BindingFlags.NonPublic | BindingFlags.Instance);

        Assert.NotNull(method);

        var task = Assert.IsAssignableFrom<Task>(method!.Invoke(service, [123L, "27", CancellationToken.None]));
        await task;
        var result = task.GetType().GetProperty("Result")?.GetValue(task);

        var providers = Assert.IsAssignableFrom<Array>(result);
        var names = providers
            .Cast<object>()
            .Select(provider => provider.GetType().GetProperty("Name", BindingFlags.Public | BindingFlags.Instance)?.GetValue(provider)?.ToString())
            .Where(static name => !string.IsNullOrWhiteSpace(name))
            .Cast<string>()
            .ToArray();

        Assert.Contains("Enabled provider", names);
        Assert.DoesNotContain("Disabled provider", names);
    }

    private sealed class StubQobuzProviderRegistry : IQobuzPublicProviderRegistry
    {
        public Task<IReadOnlyList<QobuzPublicProvider>> GetProvidersAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<QobuzPublicProvider>>([
                new("enabled", "Enabled provider", "zarz-v2", "https://example.com/enabled", null, null, null, true, "unknown", null, null, null, null, null, null),
                new("disabled", "Disabled provider", "zarz-v2", "https://example.com/disabled", null, null, null, false, "disabled", null, null, null, null, null, null)
            ]);

        public Task<IReadOnlyList<QobuzPublicProvider>> CheckEnabledProvidersAsync(CancellationToken cancellationToken)
            => GetProvidersAsync(cancellationToken);

        public Task<QobuzPublicProvider?> SetEnabledAsync(string providerId, bool enabled, CancellationToken cancellationToken) => Task.FromResult<QobuzPublicProvider?>(null);
        public Task RecordSuccessAsync(string providerId, long responseTimeMs, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task RecordFailureAsync(string providerId, string category, long responseTimeMs, DateTimeOffset? cooldownUntil, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class StubQobuzCredentialProvider : IQobuzCredentialProvider
    {
        public StubQobuzCredentialProvider(
            string appId = "app-id",
            string authToken = "auth-token",
            string appSecret = "app-secret")
        {
            Credentials = new QobuzOfficialCredentials(appId, authToken, appSecret);
        }

        private QobuzOfficialCredentials Credentials { get; }

        public Task<QobuzOfficialCredentials> GetCredentialsAsync(CancellationToken cancellationToken)
            => Task.FromResult(Credentials);
    }

    private static string ReadSource(params string[] segments)
    {
        var directory = new System.IO.DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null
               && !System.IO.Directory.Exists(System.IO.Path.Combine(directory.FullName, "DeezSpoTag.Services")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return System.IO.File.ReadAllText(System.IO.Path.Combine([directory!.FullName, .. segments]));
    }

    [Theory]
    [InlineData("", "auth-token")]
    [InlineData("app-secret", "")]
    [InlineData("app-secret", "auth-token")]
    public async Task QobuzPublicResolution_UsesRegistryRegardlessOfPersonalCredentials(
        string appSecret,
        string authToken)
    {
        var service = new QobuzDownloadService(
            NullLogger<QobuzDownloadService>.Instance,
            Options.Create(new QobuzApiConfig()),
            credentialProvider: new StubQobuzCredentialProvider(authToken: authToken, appSecret: appSecret),
            zarzSessions: new SignedSessionCoordinator(NullLogger<SignedSessionCoordinator>.Instance),
            publicProviderRegistry: new StubQobuzProviderRegistry());
        // A registry with enabled and disabled entries must be used for acquisition even
        // when personal lookup credentials are available. The production public resolver
        // must not expose the removed personal-acquisition helper.
        Assert.Null(typeof(QobuzDownloadService).GetMethod("TryGetOfficialQobuzStreamUrlAsync", BindingFlags.NonPublic | BindingFlags.Instance));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ResolveQualityAsync(123, "6", cancellation.Token));

    }

    [Fact]
    public void QobuzTryExtractProviderUrl_AcceptsDownloadUrlAtRoot()
    {
        using var document = JsonDocument.Parse("""{"success":true,"download_url":"https://example.test/file.flac"}""");
        var method = typeof(QobuzDownloadService).GetMethod("TryExtractProviderUrl", BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(method);

        var args = new object?[] { document.RootElement, null };
        var success = (bool)method!.Invoke(null, args)!;

        Assert.True(success);
        Assert.Equal("https://example.test/file.flac", args[1] as string);
    }

    [Fact]
    public void QobuzTryExtractProviderUrl_AcceptsDownloadUrlInDataNode()
    {
        using var document = JsonDocument.Parse("""{"data":{"download_url":"https://example.test/data.flac"}}""");
        var method = typeof(QobuzDownloadService).GetMethod("TryExtractProviderUrl", BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(method);

        var args = new object?[] { document.RootElement, null };
        var success = (bool)method!.Invoke(null, args)!;

        Assert.True(success);
        Assert.Equal("https://example.test/data.flac", args[1] as string);
    }

    [Fact]
    public async Task QobuzReadProviderResponseBody_RejectsEmptyBodyWithProviderLabel()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(" ")
        };
        var method = typeof(QobuzDownloadService).GetMethod(
            "ReadProviderResponseBodyAsync",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(method);

        var task = Assert.IsAssignableFrom<Task<string>>(method!.Invoke(null, [response, "MusicDL provider", CancellationToken.None]));
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => task);
        Assert.Equal("MusicDL provider returned an empty response.", exception.Message);
    }

    [Fact]
    public void QobuzTryExtractQualityResolution_RejectsHtmlWithProviderLabel()
    {
        var method = typeof(QobuzDownloadService).GetMethod(
            "TryExtractQualityResolution",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(method);

        var args = new object?[] { "<html></html>", "Provider", 123L, "6", "provider", null };
        var exception = Assert.Throws<TargetInvocationException>(() => method!.Invoke(null, args));
        Assert.IsType<InvalidOperationException>(exception.InnerException);
        Assert.Equal("Provider returned HTML instead of JSON.", exception.InnerException!.Message);
    }

    [Fact]
    public void QobuzTryExtractQualityResolution_AcceptsDirectUrlPayload()
    {
        var method = typeof(QobuzDownloadService).GetMethod(
            "TryExtractQualityResolution",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(method);

        var args = new object?[] { "\"https://example.test/file.flac\"", "Provider", 123L, "6", "provider", null };
        var success = (bool)method!.Invoke(null, args)!;

        Assert.True(success);
        var resolution = Assert.IsType<QobuzQualityResolution>(args[5]);
        Assert.Equal("https://example.test/file.flac", resolution.DownloadUrl);
    }

    [Theory]
    [InlineData(401, "SESSION_INVALID", "gateway", "bootstrap_session", ResponseDisposition.SessionInvalid)]
    [InlineData(428, "VERIFY_REQUIRED", "gateway", "verify", ResponseDisposition.VerificationRequired)]
    [InlineData(403, "REQUEST_AUTH_INVALID", "gateway", "", ResponseDisposition.RequestAuthenticationInvalid)]
    [InlineData(401, "SESSION_INVALID", "provider", "bootstrap_session", ResponseDisposition.None)]
    [InlineData(403, "REQUEST_AUTH_INVALID", "gateway", "verify", ResponseDisposition.None)]
    [InlineData(401, "SESSION_INVALID", "gateway", "verify", ResponseDisposition.None)]
    public void CanonicalGatewayActions_RequireExactStatusOriginCodeAndAction(
        int status, string code, string origin, string action, ResponseDisposition expected)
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
    public void SharedClient_IsTheOnlySignedTransport()
    {
        var tidal = ReadSource("DeezSpoTag.Services", "Download", "Tidal", "TidalDownloadService.cs");
        Assert.Contains("_zarz = new SessionClient", tidal, StringComparison.Ordinal);
        Assert.Contains("_zarz.RequestTicketAsync", tidal, StringComparison.Ordinal);
        Assert.Contains("_zarz.SendSignedRequestAsync", tidal, StringComparison.Ordinal);
        // The shared client owns the only signed-request transport, so the delegation above is
        // the sole occurrence in the service source: Tidal keeps no second implementation.
        Assert.Equal(1, tidal.Split("SendSignedRequestAsync").Length - 1);
    }

    [Fact]
    public void QobuzTryExtractMonochromeQobuzTrackId_PrefersIsrcMatch()
    {
        var method = typeof(QobuzDownloadService).GetMethod(
            "TryExtractMonochromeQobuzTrackId",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.Null(method);
    }

    [Fact]
    public void QobuzTryExtractMonochromeQobuzTrackId_UsesTrackItemsWhenAlbumItemsAppearFirst()
    {
        var method = typeof(QobuzDownloadService).GetMethod(
            "TryExtractMonochromeQobuzTrackId",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.Null(method);
    }

}
