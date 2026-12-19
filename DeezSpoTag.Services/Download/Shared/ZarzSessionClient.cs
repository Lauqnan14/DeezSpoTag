using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeezSpoTag.Services.Download.Fallback;

namespace DeezSpoTag.Services.Download.Shared;

/// <summary>Provider-independent identity for a Zarz signed-session client.</summary>
public sealed record ZarzSessionClientOptions(
    string Source,
    string ProviderName,
    string AppVersion,
    string BaseUrl,
    string DownloadPath,
    string ResourcePrefix,
    Func<string, string, string> BuildBootstrapQuery,
    Func<string?, string?, string?, string, string, string, string?, string?> ResolveVerificationUrl,
    Func<HttpClient, Uri, string, string, string, string, CancellationToken, Task<string>> ExchangeGrantAsync,
    string RefreshPath)
{
    public string BootstrapPath { get; init; } = "/bootstrap";
    public string ChallengePath { get; init; } = "/challenge";
    public string ExchangePath { get; init; } = "/session/exchange";
    public string TicketPath { get; init; } = "/tickets";
    public string SchemeLabel { get; init; } = ZarzSignedSessionContract.SchemeLabel;
    public int TimeWindowSeconds { get; init; } = ZarzSignedSessionContract.TimeWindowSeconds;
}

/// <summary>Reference-derived canonical signing output for one signed request.</summary>
public sealed record ZarzSignedVector(string BodyHash, string CanonicalText, string Signature);

/// <summary>
/// The single implementation of the Zarz ticket/signing/bootstrap/refresh/verification protocol.
/// Amazon, Qobuz and Tidal differ only in the values supplied by <see cref="ZarzSessionClientOptions"/>.
/// </summary>
public sealed class ZarzSessionClient
{
    private const int TimeWindowSeconds = ZarzSignedSessionContract.TimeWindowSeconds;
    private const string Scheme = ZarzSignedSessionContract.SchemeLabel;
    private const string Platform = ZarzSignedSessionContract.Platform;
    private const int MaxProviderRetries = 2;
    private static readonly TimeSpan MaxProviderRetryWait = TimeSpan.FromSeconds(120);

    private static readonly JsonSerializerOptions SerializerOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly ZarzSessionClientOptions _options;
    private readonly Func<ZarzSessionClientOptions>? _resolveOptions;
    private readonly Func<HttpClient> _clientFactory;
    private readonly ZarzSignedSessionCoordinator _sessions;
    private readonly Action<string, long, bool>? _recordTiming;

    public ZarzSessionClient(
        ZarzSessionClientOptions options,
        Func<HttpClient> clientFactory,
        ZarzSignedSessionCoordinator sessions,
        Func<ZarzSessionClientOptions>? resolveOptions = null,
        Action<string, long, bool>? recordTiming = null)
    {
        _options = options;
        _resolveOptions = resolveOptions;
        _clientFactory = clientFactory;
        _sessions = sessions;
        _recordTiming = recordTiming;
    }

    /// <summary>Constructor options (the compile-time fallback). Live operations use <see cref="CurrentOptions"/>.</summary>
    public ZarzSessionClientOptions Options => _options;

    /// <summary>Options snapshot for one operation: the resolver's current definition when wired, else the constructor options. Captured once per operation so a mid-flight definition update cannot mix snapshots.</summary>
    private ZarzSessionClientOptions CurrentOptions => _resolveOptions?.Invoke() ?? _options;

    /// <summary>Download path from the current options snapshot (not manifest-updatable; app-bundled per provider).</summary>
    public string DownloadPath => CurrentOptions.DownloadPath;

    public Uri BuildUri(string path) => BuildUri(CurrentOptions, path);

    private static Uri BuildUri(ZarzSessionClientOptions options, string path)
        => new($"{options.BaseUrl.TrimEnd('/')}/{path.TrimStart('/')}");

    public static string BuildFailure(string name, HttpResponseMessage response, string body)
        => $"{name} failed with HTTP {(int)response.StatusCode}: {body.Trim()}";

    public static DateTimeOffset? ParseExpiry(string? value)
        => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed) ? parsed : null;

    /// <summary>The ticket resource hash matches the key the gateway derives from the descriptor body.</summary>
    public static string BuildResourceHash(string providerPrefix, string resourceKey)
        => Convert.ToHexString(SHA256.HashData(
                Encoding.UTF8.GetBytes($"{providerPrefix}:track:{resourceKey.ToLowerInvariant()}")))
            .ToLowerInvariant();

    /// <summary>
    /// Independent, deterministic form of the shared signing algorithm. Transport and tests both
    /// use this helper; test expectations remain literals derived from the pinned reference.
    /// </summary>
    public static ZarzSignedVector BuildSignedVector(
        string sessionId,
        string secret,
        string appVersion,
        HttpMethod method,
        string path,
        byte[] body,
        DateTimeOffset timestamp,
        string nonce)
        => BuildSignedVector(sessionId, secret, appVersion, method, path, body, timestamp, nonce, Scheme, TimeWindowSeconds);

    public static ZarzSignedVector BuildSignedVector(
        string sessionId,
        string secret,
        string appVersion,
        HttpMethod method,
        string path,
        byte[] body,
        DateTimeOffset timestamp,
        string nonce,
        string schemeLabel,
        int timeWindowSeconds)
    {
        var timestampValue = timestamp.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        var bodyHash = Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant();
        var uri = new Uri($"https://gateway.invalid/{path.TrimStart('/')}");
        var escapedPath = uri.GetComponents(UriComponents.Path, UriFormat.UriEscaped);
        var canonical = string.Join('\n',
            schemeLabel,
            method.Method.ToUpperInvariant(),
            "/" + escapedPath.TrimStart('/'),
            string.Empty,
            bodyHash,
            timestampValue,
            nonce,
            sessionId,
            appVersion,
            Platform);
        var window = timestamp.ToUnixTimeSeconds() / timeWindowSeconds;
        var rollingKey = Base64UrlNoPadding(HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{window}:{sessionId}")));
        var signature = Base64UrlNoPadding(HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(rollingKey), Encoding.UTF8.GetBytes(canonical)));
        return new(bodyHash, canonical, signature);
    }

    private Task EnsureScopeAsync(ZarzSessionClientOptions options, CancellationToken cancellationToken)
        => _sessions.RegisterScopeAsync(options, cancellationToken);

    private Task EnsureScopeAsync(CancellationToken cancellationToken)
        => EnsureScopeAsync(CurrentOptions, cancellationToken);

    public async Task<bool> HasUsableSessionAsync(CancellationToken cancellationToken)
    {
        var options = CurrentOptions;
        await EnsureScopeAsync(options, cancellationToken);
        return await _sessions.HasUsableSessionAsync(options.Source, cancellationToken);
    }

    public async Task<ZarzSessionStatus> GetStatusAsync(CancellationToken cancellationToken)
    {
        var options = CurrentOptions;
        await EnsureScopeAsync(options, cancellationToken);
        return await _sessions.GetStatusAsync(options.Source, cancellationToken);
    }

    public async Task<bool> PeekUsableSessionAsync(CancellationToken cancellationToken)
    {
        var options = CurrentOptions;
        await EnsureScopeAsync(options, cancellationToken);
        return await _sessions.PeekUsableSessionAsync(options.Source, cancellationToken);
    }

    public async Task<string?> BeginVerificationAsync(
        CancellationToken cancellationToken,
        string? publicAppBaseUrl = null,
        Func<CancellationToken, Task>? afterBegin = null)
    {
        var options = CurrentOptions;
        await EnsureScopeAsync(options, cancellationToken);
        var verificationUrl = await _sessions.BeginVerificationAsync(
            options.Source,
            (current, token) => BootstrapSessionAsync(current, publicAppBaseUrl, token, options),
            cancellationToken);
        if (afterBegin is not null)
        {
            await afterBegin(cancellationToken);
        }
        return verificationUrl;
    }

    public async Task CompleteVerificationAsync(
        string grant,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task>? afterComplete = null)
    {
        var options = CurrentOptions;
        await EnsureScopeAsync(options, cancellationToken);
        var providerName = options.ProviderName;
        if (string.IsNullOrWhiteSpace(grant))
        {
            throw new ArgumentException($"{providerName} public download grant is required.", nameof(grant));
        }

        await _sessions.CompleteVerificationAsync(
            options.Source,
            grant.Trim(),
            async (record, verificationGrant, token) =>
            {
                var body = await options.ExchangeGrantAsync(
                    _clientFactory(),
                    BuildUri(options, options.ExchangePath),
                    $"SpotiFLAC-Mobile/{options.AppVersion}",
                    verificationGrant,
                    record.InstallId,
                    options.AppVersion,
                    token);
                var exchanged = JsonSerializer.Deserialize<ZarzBootstrapResponse>(body, SerializerOptions);
                if (string.IsNullOrWhiteSpace(exchanged?.SessionId)
                    || string.IsNullOrWhiteSpace(exchanged?.SessionSecret)
                    || string.IsNullOrWhiteSpace(exchanged?.ExpiresAt))
                {
                    // A nonempty but unparseable expiry stays compatible (unknown expiry); a
                    // missing or empty field is a broken exchange response.
                    throw new InvalidOperationException(
                        $"{providerName} session exchange response is missing session fields.");
                }
                return new ZarzSignedSession
                {
                    InstallId = record.InstallId,
                    SessionId = exchanged.SessionId!,
                    SessionSecret = exchanged.SessionSecret!,
                    ExpiresAt = ParseExpiry(exchanged.ExpiresAt)
                };
            },
            cancellationToken);
        if (afterComplete is not null)
        {
            await afterComplete(cancellationToken);
        }
    }

    public async Task<string> RequestTicketAsync(string resourceKey, CancellationToken cancellationToken)
    {
        var options = CurrentOptions;
        await EnsureScopeAsync(options, cancellationToken);
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            capability = "download_ticket",
            provider = options.ResourcePrefix,
            resource_hash = BuildResourceHash(options.ResourcePrefix, resourceKey)
        });
        ZarzSignedSession? signedSession = null;
        using var response = await SendSignedRequestAsync(HttpMethod.Post, options.TicketPath, payload, null,
            cancellationToken, onSigned: session => signedSession = session);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            // Keep the full parsed contract, advertised retry instant and HTTP status for the
            // queue instead of collapsing a structured gateway answer into a prose-only failure.
            var failure = new HttpRequestException(
                BuildFailure($"{options.ProviderName} ticket provider", response, body), null, response.StatusCode);
            FallbackFailureClassifier.AttachProviderErrorContract(failure, body);
            var retryAfter = ZarzSignedSessionContract.ReadRetryAfterSeconds(response, body);
            if (retryAfter.HasValue)
            {
                failure.Data[FallbackFailureClassifier.ProviderRetryAfterUtc] =
                    DateTimeOffset.UtcNow.AddSeconds(retryAfter.Value);
            }
            throw failure;
        }
        var ticket = JsonSerializer.Deserialize<ZarzTicketResponse>(body, SerializerOptions);
        var value = !string.IsNullOrWhiteSpace(ticket?.TicketId) ? ticket.TicketId : ticket?.Ticket;
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"{options.ProviderName} ticket provider did not return a ticket.");
        }
        if (signedSession is not null)
        {
            // Entitlement is durable bookkeeping for a ticket the gateway already issued: a
            // cancelled request or an unwritable session file must never turn that success into
            // a failure. The generation fence discards a stale confirmation on the next read.
            try
            {
                await _sessions.ConfirmDownloadEntitlementAsync(
                    options.Source, signedSession, CancellationToken.None);
            }
            catch (IOException)
            {
                // Documented above: entitlement confirmation is best-effort bookkeeping;
                // the issued ticket remains usable even if confirming it failed on disk.
            }
        }
        return value;
    }

    public Task<HttpResponseMessage> SendSignedRequestAsync(
        HttpMethod method,
        string path,
        byte[] body,
        IReadOnlyDictionary<string, string>? headers,
        CancellationToken cancellationToken,
        bool allowSessionRetry = true,
        bool allowSessionRefresh = true,
        Action<ZarzSignedSession>? onSigned = null)
        => SendSignedRequestAsync(CurrentOptions, method, path, body, headers, cancellationToken,
            allowSessionRetry, allowSessionRefresh, onSigned);

    private async Task<HttpResponseMessage> SendSignedRequestAsync(
        ZarzSessionClientOptions options,
        HttpMethod method,
        string path,
        byte[] body,
        IReadOnlyDictionary<string, string>? headers,
        CancellationToken cancellationToken,
        bool allowSessionRetry = true,
        bool allowSessionRefresh = true,
        Action<ZarzSignedSession>? onSigned = null)
    {
        await EnsureScopeAsync(options, cancellationToken);
        var sessionRetried = false;
        var authRetried = false;
        var stage = path == options.TicketPath
            ? "ticket"
            : path == options.RefreshPath ? "refresh" : "download";
        for (var providerRetry = 0; ; providerRetry++)
        {
            var sessionStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            ZarzSignedSession session;
            var sessionResolved = false;
            try
            {
                session = await _sessions.EnsureSessionAsync(
                    options.Source,
                    (current, token) => BootstrapSessionAsync(current, publicAppBaseUrl: null, token, options),
                    allowSessionRefresh ? (current, token) => RefreshSessionAsync(current, token, options) : null,
                    cancellationToken);
                sessionResolved = true;
            }
            finally
            {
                _recordTiming?.Invoke("provider-session",
                    (long)System.Diagnostics.Stopwatch.GetElapsedTime(sessionStarted).TotalMilliseconds,
                    sessionResolved);
            }
            var credentialKey = CredentialKey(session);
            var uri = BuildUri(options, path);
            var timestamp = DateTimeOffset.UtcNow;
            var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
            var vector = BuildSignedVector(session.SessionId, session.SessionSecret, options.AppVersion,
                method, uri.AbsolutePath + uri.Query, body, timestamp, nonce, options.SchemeLabel, options.TimeWindowSeconds);

            using var request = new HttpRequestMessage(method, uri);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            request.Headers.TryAddWithoutValidation("User-Agent", $"SpotiFLAC-Mobile/{options.AppVersion}");
            request.Headers.TryAddWithoutValidation("X-Zarz-Session", session.SessionId);
            request.Headers.TryAddWithoutValidation("X-Zarz-Timestamp",
                timestamp.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture));
            request.Headers.TryAddWithoutValidation("X-Zarz-Nonce", nonce);
            request.Headers.TryAddWithoutValidation("X-Zarz-Body-SHA256", vector.BodyHash);
            request.Headers.TryAddWithoutValidation("X-Zarz-Signature", vector.Signature);
            request.Headers.TryAddWithoutValidation("X-Zarz-App-Version", options.AppVersion);
            request.Headers.TryAddWithoutValidation("X-Zarz-Platform", Platform);
            if (body.Length > 0)
            {
                request.Content = new ByteArrayContent(body);
                request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            }
            if (headers is not null)
            {
                foreach (var header in headers)
                {
                    request.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }

            var requestStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            HttpResponseMessage response;
            try
            {
                response = await _clientFactory().SendAsync(request, cancellationToken);
            }
            catch
            {
                _recordTiming?.Invoke(stage,
                    (long)System.Diagnostics.Stopwatch.GetElapsedTime(requestStarted).TotalMilliseconds,
                    false);
                throw;
            }
            _recordTiming?.Invoke(stage,
                (long)System.Diagnostics.Stopwatch.GetElapsedTime(requestStarted).TotalMilliseconds,
                response.IsSuccessStatusCode);
            if (response.IsSuccessStatusCode)
            {
                onSigned?.Invoke(session);
                return response;
            }

            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
            var contract = ZarzSignedSessionCoordinator.ParseContract(responseBody);
            if (IsProviderRetry(response.StatusCode, contract) && providerRetry < MaxProviderRetries)
            {
                response.Dispose();
                await Task.Delay(ProviderRetryDelay(contract), cancellationToken);
                continue;
            }

            var disposition = await _sessions.ProcessResponseAsync(
                options.Source, session, response.StatusCode, responseBody, cancellationToken, stage);
            if (allowSessionRetry
                && !sessionRetried
                && disposition is (ZarzResponseDisposition.SessionInvalid
                    or ZarzResponseDisposition.VerificationRequired
                    or ZarzResponseDisposition.RetryWithCurrentSession))
            {
                // A gateway VERIFY_REQUIRED blocks this generation, but bootstrap can
                // silently reissue a session for the same install. Let EnsureSessionAsync
                // use the coordinator's single flight; a challenge still fails closed.
                // Retry this signed operation only once, even if the replacement is rejected.
                response.Dispose();
                sessionRetried = true;
                continue;
            }
            if (disposition == ZarzResponseDisposition.RequestAuthenticationInvalid && !authRetried)
            {
                var latest = await _sessions.ReadSessionAsync(options.Source, cancellationToken);
                if (latest?.IsUsableAt(DateTimeOffset.UtcNow) == true
                    && !string.Equals(CredentialKey(latest), credentialKey, StringComparison.Ordinal))
                {
                    response.Dispose();
                    authRetried = true;
                    continue;
                }
            }
            if (disposition == ZarzResponseDisposition.VerificationRequired)
            {
                response.Dispose();
                throw new InvalidOperationException($"{options.ProviderName} public download verification is required.");
            }
            if (disposition == ZarzResponseDisposition.SessionInvalid)
            {
                response.Dispose();
                throw new InvalidOperationException(
                    $"{options.ProviderName} public download session is invalid and must be renewed.");
            }
            return response;
        }
    }

    internal static bool IsProviderRetry(HttpStatusCode status, ZarzErrorContract contract)
        => status == HttpStatusCode.ServiceUnavailable
           && contract.Origin == "provider"
           && contract.Code == "PROVIDER_UNAVAILABLE"
           && contract.Retryable
           && contract.RetryMode == "same_operation";

    internal static TimeSpan ProviderRetryDelay(ZarzErrorContract contract)
    {
        var seconds = contract.RetryAfterSeconds > 0 ? contract.RetryAfterSeconds : 1;
        return TimeSpan.FromSeconds(Math.Min(seconds, MaxProviderRetryWait.TotalSeconds));
    }

    public Task<ZarzSessionBootstrapResult> BootstrapSessionAsync(
        ZarzSignedSession? current,
        string? publicAppBaseUrl,
        CancellationToken cancellationToken)
        => BootstrapSessionAsync(current, publicAppBaseUrl, cancellationToken, CurrentOptions);

    private async Task<ZarzSessionBootstrapResult> BootstrapSessionAsync(
        ZarzSignedSession? current,
        string? publicAppBaseUrl,
        CancellationToken cancellationToken,
        ZarzSessionClientOptions options)
    {
        var installId = string.IsNullOrWhiteSpace(current?.InstallId)
            ? Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant()
            : current.InstallId;
        var builder = new UriBuilder(BuildUri(options, options.BootstrapPath))
        {
            Query = options.BuildBootstrapQuery(installId, options.AppVersion)
        };
        HttpResponseMessage? response = null;
        var body = string.Empty;
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, builder.Uri);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            request.Headers.TryAddWithoutValidation("User-Agent", $"SpotiFLAC-Mobile/{options.AppVersion}");
            response = await _clientFactory().SendAsync(request, cancellationToken);
            body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (response.IsSuccessStatusCode) break;
            // The gateway answers a transient 503 "Temporarily busy" under load; retry
            // a bounded number of times (honouring Retry-After) before surfacing it.
            if ((response.StatusCode is HttpStatusCode.ServiceUnavailable or HttpStatusCode.TooManyRequests)
                && attempt < 2)
            {
                var delaySeconds = ZarzSignedSessionContract.ReadRetryAfterSeconds(response, body) ?? (1 << attempt);
                var delay = TimeSpan.FromSeconds(Math.Min(delaySeconds, 10));
                response.Dispose();
                response = null;
                await Task.Delay(delay, cancellationToken);
                continue;
            }
            break;
        }
        using var bootstrapResponse = response ?? throw new InvalidOperationException($"{options.ProviderName} session bootstrap failed.");
        response = bootstrapResponse;
        var verificationRequired = ZarzSignedSessionCoordinator.Classify(
            response.StatusCode, ZarzSignedSessionCoordinator.ParseContract(body))
            == ZarzResponseDisposition.VerificationRequired;
        if (!response.IsSuccessStatusCode && !verificationRequired)
        {
            var rateLimit = ZarzSessionRateLimitException.TryCreate(
                $"{options.ProviderName} session bootstrap", response.StatusCode, body, response);
            if (rateLimit is not null)
            {
                throw rateLimit;
            }
            throw new InvalidOperationException(BuildFailure($"{options.ProviderName} session bootstrap", response, body));
        }
        var payload = JsonSerializer.Deserialize<ZarzBootstrapResponse>(body, SerializerOptions);
        var record = new ZarzSignedSession
        {
            InstallId = installId,
            SessionId = payload?.SessionId ?? string.Empty,
            SessionSecret = payload?.SessionSecret ?? string.Empty,
            ExpiresAt = ParseExpiry(payload?.ExpiresAt)
        };
        var verificationUrl = options.ResolveVerificationUrl(
            payload?.AuthUrl,
            payload?.ChallengeUrl,
            payload?.ChallengeId,
            options.BaseUrl,
            options.ChallengePath,
            installId,
            publicAppBaseUrl);
        // Upstream Mornye bootstrap only treats the response as a session when it
        // carries credentials AND an expiry string (Bootstrap::Session). A credential
        // pair without expiry would be stored as never-refresh-due (NeedsRefreshAt
        // requires an expiry) and then die server-side at its real TTL as
        // SESSION_INVALID in the middle of a download batch. Require the expiry
        // string exactly like the exchange path; otherwise fall through to the
        // challenge path without persisting those credentials.
        var hasBootstrapSession = response.IsSuccessStatusCode && record.IsUsable
            && !string.IsNullOrWhiteSpace(payload?.ExpiresAt);
        // Background callers have no trusted web origin. An ID-only challenge is still
        // a valid verification requirement, not a malformed bootstrap. Save only the
        // install identity; interactive verification will mint a callback-bound URL.
        var hasBackgroundChallenge = !string.IsNullOrWhiteSpace(payload?.ChallengeId)
            && string.IsNullOrWhiteSpace(publicAppBaseUrl);
        if (!hasBootstrapSession && string.IsNullOrWhiteSpace(verificationUrl) && !hasBackgroundChallenge)
        {
            // Sanitized shape flags only: no token, secret, challenge URL or raw body is exposed.
            throw new InvalidOperationException(
                $"{options.ProviderName} session bootstrap did not return a verification challenge " +
                $"(status={(int)response.StatusCode}, " +
                $"sessionId={body.Contains("session_id", StringComparison.OrdinalIgnoreCase)}, " +
                $"secret={body.Contains("session_secret", StringComparison.OrdinalIgnoreCase)}, " +
                $"challenge={body.Contains("challenge_id", StringComparison.OrdinalIgnoreCase) || body.Contains("auth_url", StringComparison.OrdinalIgnoreCase) || body.Contains("challenge_url", StringComparison.OrdinalIgnoreCase)}).");
        }
        if (!hasBootstrapSession)
        {
            record = new ZarzSignedSession { InstallId = installId };
        }
        return new(record, string.IsNullOrWhiteSpace(verificationUrl) ? null : verificationUrl);
    }

    public Task<ZarzSignedSession> RefreshSessionAsync(ZarzSignedSession current, CancellationToken cancellationToken)
        => RefreshSessionAsync(current, cancellationToken, CurrentOptions);

    /// <summary>
    /// Background keep-alive for an already-verified stored session: refreshes it when
    /// the server expiry enters the refresh skew, and silently re-bootstraps an expired
    /// verified install through the shared single-flight. A provider with no stored
    /// credentials is left alone (no challenge is minted for never-verified installs),
    /// so this is safe to run on a timer with no user interaction. Returns whether a
    /// usable session exists afterwards. Verification-required answers (the gateway
    /// demands a fresh interactive verification) return false instead of throwing;
    /// transport failures propagate to the caller.
    /// </summary>
    public async Task<bool> RefreshSessionIfDueAsync(CancellationToken cancellationToken)
    {
        var options = CurrentOptions;
        await EnsureScopeAsync(options, cancellationToken);
        var record = await _sessions.ReadSessionAsync(options.Source, cancellationToken);
        if (record is null || !record.HasCredentials)
        {
            return false;
        }
        try
        {
            var session = await _sessions.EnsureSessionAsync(
                options.Source,
                (current, token) => BootstrapSessionAsync(current, publicAppBaseUrl: null, token, options),
                (current, token) => RefreshSessionAsync(current, token, options),
                cancellationToken);
            return session.IsUsableAt(DateTimeOffset.UtcNow);
        }
        catch (InvalidOperationException)
        {
            // VerificationRequired and gateway bootstrap/refresh rejections: the stored
            // session could not be kept alive automatically this tick.
            return false;
        }
    }

    private async Task<ZarzSignedSession> RefreshSessionAsync(
        ZarzSignedSession current,
        CancellationToken cancellationToken,
        ZarzSessionClientOptions options)
    {
        var bodyBytes = JsonSerializer.SerializeToUtf8Bytes(new { install_id = current.InstallId });
        using var response = await SendSignedRequestAsync(
            options, HttpMethod.Post, options.RefreshPath, bodyBytes, null, cancellationToken,
            allowSessionRetry: false, allowSessionRefresh: false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(BuildFailure($"{options.ProviderName} session refresh", response, body));
        }
        var refreshed = JsonSerializer.Deserialize<ZarzBootstrapResponse>(body, SerializerOptions);
        // A refresh without a parseable expiry must not be saved as a successful renewal:
        // falling back to the current (near-term) expiry would keep the session
        // refresh-due forever and then let it lapse mid-batch. Fail the refresh instead;
        // the coordinator keeps the still-usable session for this tick and retries.
        var refreshedExpiry = ParseExpiry(refreshed?.ExpiresAt);
        if (refreshedExpiry is null)
        {
            throw new InvalidOperationException($"{options.ProviderName} session refresh did not return an expiry.");
        }

        return new ZarzSignedSession
        {
            InstallId = current.InstallId,
            SessionId = string.IsNullOrWhiteSpace(refreshed?.SessionId) ? current.SessionId : refreshed.SessionId,
            SessionSecret = string.IsNullOrWhiteSpace(refreshed?.SessionSecret) ? current.SessionSecret : refreshed.SessionSecret,
            ExpiresAt = refreshedExpiry
        };
    }

    /// <summary>
    /// Identity of one issued credential generation (session id plus secret fingerprint). A
    /// gateway rotation that keeps the session id but changes the secret is a different
    /// generation for the request-auth retry comparison.
    /// </summary>
    private static string CredentialKey(ZarzSignedSession session)
        => Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes($"{session.SessionId}\n{session.SessionSecret}"))).ToLowerInvariant();

    private static string Base64UrlNoPadding(byte[] value)
        => Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

internal sealed class ZarzBootstrapResponse
{
    [JsonPropertyName("auth_url")] public string? AuthUrl { get; set; }
    [JsonPropertyName("challenge_url")] public string? ChallengeUrl { get; set; }
    [JsonPropertyName("session_id")] public string? SessionId { get; set; }
    [JsonPropertyName("session_secret")] public string? SessionSecret { get; set; }
    [JsonPropertyName("expires_at")] public string? ExpiresAt { get; set; }
    [JsonPropertyName("challenge_id")] public string? ChallengeId { get; set; }
}

internal sealed class ZarzTicketResponse
{
    [JsonPropertyName("ticket_id")] public string? TicketId { get; set; }
    [JsonPropertyName("ticket")] public string? Ticket { get; set; }
}
