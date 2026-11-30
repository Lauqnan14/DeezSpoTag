using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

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
    string RefreshPath);

/// <summary>
/// The single implementation of the Zarz ticket/signing/bootstrap/refresh/verification protocol.
/// Amazon and Qobuz differ only in the values supplied by <see cref="ZarzSessionClientOptions"/>.
/// </summary>
public sealed class ZarzSessionClient
{
    private const string TicketPath = "/tickets";
    private const string BootstrapPath = "/bootstrap";
    private const string ChallengePath = "/challenge";
    private const string ExchangePath = "/session/exchange";
    private const int TimeWindowSeconds = ZarzSignedSessionContract.TimeWindowSeconds;
    private const string Scheme = ZarzSignedSessionContract.SchemeLabel;
    private const string Platform = ZarzSignedSessionContract.Platform;

    private static readonly JsonSerializerOptions SerializerOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly ZarzSessionClientOptions _options;
    private readonly Func<HttpClient> _clientFactory;
    private readonly ZarzSignedSessionCoordinator _sessions;

    public ZarzSessionClient(
        ZarzSessionClientOptions options,
        Func<HttpClient> clientFactory,
        ZarzSignedSessionCoordinator sessions)
    {
        _options = options;
        _clientFactory = clientFactory;
        _sessions = sessions;
    }

    public ZarzSessionClientOptions Options => _options;

    public Uri BuildUri(string path) => new($"{_options.BaseUrl.TrimEnd('/')}/{path.TrimStart('/')}");

    public static string BuildFailure(string name, HttpResponseMessage response, string body)
        => $"{name} failed with HTTP {(int)response.StatusCode}: {body.Trim()}";

    public static DateTimeOffset? ParseExpiry(string? value)
        => DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var parsed) ? parsed : null;

    public Task<bool> HasUsableSessionAsync(CancellationToken cancellationToken)
        => _sessions.HasUsableSessionAsync(_options.Source, cancellationToken);

    public Task<bool> PeekUsableSessionAsync(CancellationToken cancellationToken)
        => _sessions.PeekUsableSessionAsync(_options.Source, cancellationToken);

    public Task<string?> BeginVerificationAsync(
        CancellationToken cancellationToken,
        string? publicAppBaseUrl = null,
        Func<CancellationToken, Task>? afterBegin = null)
        => BeginVerificationCoreAsync(publicAppBaseUrl, afterBegin, cancellationToken);

    private async Task<string?> BeginVerificationCoreAsync(
        string? publicAppBaseUrl,
        Func<CancellationToken, Task>? afterBegin,
        CancellationToken cancellationToken)
    {
        var verificationUrl = await _sessions.BeginVerificationAsync(
            _options.Source,
            (current, token) => BootstrapSessionAsync(current, publicAppBaseUrl, token),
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
        var providerName = _options.ProviderName;
        if (string.IsNullOrWhiteSpace(grant))
        {
            throw new ArgumentException($"{providerName} public download grant is required.", nameof(grant));
        }

        await _sessions.CompleteVerificationAsync(
            _options.Source,
            grant.Trim(),
            async (record, verificationGrant, token) =>
            {
                var body = await _options.ExchangeGrantAsync(
                    _clientFactory(),
                    BuildUri(ExchangePath),
                    $"SpotiFLAC-Mobile/{_options.AppVersion}",
                    verificationGrant,
                    record.InstallId,
                    _options.AppVersion,
                    token);
                var exchanged = JsonSerializer.Deserialize<ZarzBootstrapResponse>(body, SerializerOptions);
                return new ZarzSignedSession
                {
                    InstallId = record.InstallId,
                    SessionId = exchanged?.SessionId ?? string.Empty,
                    SessionSecret = exchanged?.SessionSecret ?? string.Empty,
                    ExpiresAt = ParseExpiry(exchanged?.ExpiresAt)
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
        var resourceHash = Convert.ToHexString(SHA256.HashData(
                Encoding.UTF8.GetBytes($"{_options.ResourcePrefix}:track:{resourceKey.ToLowerInvariant()}")))
            .ToLowerInvariant();
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            capability = "download_ticket",
            provider = _options.ResourcePrefix,
            resource_hash = resourceHash
        });
        using var response = await SendSignedRequestAsync(HttpMethod.Post, TicketPath, payload, null, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(BuildFailure($"{_options.ProviderName} ticket provider", response, body));
        }
        var ticket = JsonSerializer.Deserialize<ZarzTicketResponse>(body, SerializerOptions);
        var value = !string.IsNullOrWhiteSpace(ticket?.TicketId) ? ticket.TicketId : ticket?.Ticket;
        return !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new InvalidOperationException($"{_options.ProviderName} ticket provider did not return a ticket.");
    }

    public async Task<HttpResponseMessage> SendSignedRequestAsync(
        HttpMethod method,
        string path,
        byte[] body,
        IReadOnlyDictionary<string, string>? headers,
        CancellationToken cancellationToken,
        bool allowSessionRetry = true,
        bool allowSessionRefresh = true)
    {
        var session = await _sessions.EnsureSessionAsync(
            _options.Source,
            (current, token) => BootstrapSessionAsync(current, publicAppBaseUrl: null, token),
            allowSessionRefresh ? (current, token) => RefreshSessionAsync(current, token) : null,
            cancellationToken);
        var uri = BuildUri(path);
        var timestamp = DateTimeOffset.UtcNow;
        var timestampValue = timestamp.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        var bodyHash = Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant();
        var window = timestamp.ToUnixTimeSeconds() / TimeWindowSeconds;
        var rollingInput = $"{window}:{session.SessionId}";
        var rollingKey = Base64UrlNoPadding(HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(session.SessionSecret), Encoding.UTF8.GetBytes(rollingInput)));
        var escapedPath = uri.GetComponents(UriComponents.Path, UriFormat.UriEscaped);
        var canonical = string.Join('\n',
            Scheme,
            method.Method.ToUpperInvariant(),
            "/" + escapedPath.TrimStart('/'),
            string.Empty,
            bodyHash,
            timestampValue,
            nonce,
            session.SessionId,
            _options.AppVersion,
            Platform);
        var signature = Base64UrlNoPadding(HMACSHA256.HashData(
            Encoding.UTF8.GetBytes(rollingKey), Encoding.UTF8.GetBytes(canonical)));

        using var request = new HttpRequestMessage(method, uri);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("User-Agent", $"SpotiFLAC-Mobile/{_options.AppVersion}");
        request.Headers.TryAddWithoutValidation("X-Zarz-Session", session.SessionId);
        request.Headers.TryAddWithoutValidation("X-Zarz-Timestamp", timestampValue);
        request.Headers.TryAddWithoutValidation("X-Zarz-Nonce", nonce);
        request.Headers.TryAddWithoutValidation("X-Zarz-Body-SHA256", bodyHash);
        request.Headers.TryAddWithoutValidation("X-Zarz-Signature", signature);
        request.Headers.TryAddWithoutValidation("X-Zarz-App-Version", _options.AppVersion);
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

        var response = await _clientFactory().SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
            var disposition = await _sessions.ProcessResponseAsync(
                _options.Source, session, response.StatusCode, responseBody, cancellationToken);
            if (allowSessionRetry && disposition is (ZarzResponseDisposition.SessionInvalid or ZarzResponseDisposition.RetryWithCurrentSession))
            {
                response.Dispose();
                return await SendSignedRequestAsync(
                    method, path, body, headers, cancellationToken,
                    allowSessionRetry: false, allowSessionRefresh: allowSessionRefresh);
            }
            if (disposition == ZarzResponseDisposition.VerificationRequired)
            {
                response.Dispose();
                throw new InvalidOperationException($"{_options.ProviderName} public download verification is required.");
            }
            if (disposition == ZarzResponseDisposition.SessionInvalid)
            {
                response.Dispose();
                throw new InvalidOperationException($"{_options.ProviderName} public download session is invalid and must be renewed.");
            }
        }
        return response;
    }

    public async Task<ZarzSessionBootstrapResult> BootstrapSessionAsync(
        ZarzSignedSession? current,
        string? publicAppBaseUrl,
        CancellationToken cancellationToken)
    {
        var installId = string.IsNullOrWhiteSpace(current?.InstallId)
            ? Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant()
            : current.InstallId;
        var builder = new UriBuilder(BuildUri(BootstrapPath))
        {
            Query = _options.BuildBootstrapQuery(installId, _options.AppVersion)
        };
        using var request = new HttpRequestMessage(HttpMethod.Get, builder.Uri);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("User-Agent", $"SpotiFLAC-Mobile/{_options.AppVersion}");
        using var response = await _clientFactory().SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var rateLimit = ZarzSessionRateLimitException.TryCreate(
                $"{_options.ProviderName} session bootstrap", response.StatusCode, body, response);
            if (rateLimit is not null)
            {
                throw rateLimit;
            }
            throw new InvalidOperationException(BuildFailure($"{_options.ProviderName} session bootstrap", response, body));
        }
        var payload = JsonSerializer.Deserialize<ZarzBootstrapResponse>(body, SerializerOptions);
        var record = new ZarzSignedSession
        {
            InstallId = installId,
            SessionId = payload?.SessionId ?? string.Empty,
            SessionSecret = payload?.SessionSecret ?? string.Empty,
            ExpiresAt = ParseExpiry(payload?.ExpiresAt)
        };
        var verificationUrl = _options.ResolveVerificationUrl(
            payload?.AuthUrl,
            payload?.ChallengeUrl,
            payload?.ChallengeId,
            _options.BaseUrl,
            ChallengePath,
            installId,
            publicAppBaseUrl);
        if (!record.IsUsable && string.IsNullOrWhiteSpace(verificationUrl))
        {
            // Sanitized shape flags only: no token, secret, challenge URL or raw body is exposed.
            // These distinguish an upstream contract change from a local parsing defect.
            throw new InvalidOperationException(
                $"{_options.ProviderName} session bootstrap did not return a verification challenge " +
                $"(status={(int)response.StatusCode}, " +
                $"sessionId={body.Contains("session_id", StringComparison.OrdinalIgnoreCase)}, " +
                $"secret={body.Contains("session_secret", StringComparison.OrdinalIgnoreCase)}, " +
                $"challenge={body.Contains("challenge_id", StringComparison.OrdinalIgnoreCase) || body.Contains("auth_url", StringComparison.OrdinalIgnoreCase)}).");
        }
        return new(record, string.IsNullOrWhiteSpace(verificationUrl) ? null : verificationUrl);
    }

    public async Task<ZarzSignedSession> RefreshSessionAsync(ZarzSignedSession current, CancellationToken cancellationToken)
    {
        var bodyBytes = JsonSerializer.SerializeToUtf8Bytes(new { install_id = current.InstallId });
        using var response = await SendSignedRequestAsync(
            HttpMethod.Post, _options.RefreshPath, bodyBytes, null, cancellationToken,
            allowSessionRetry: false, allowSessionRefresh: false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(BuildFailure($"{_options.ProviderName} session refresh", response, body));
        }
        var refreshed = JsonSerializer.Deserialize<ZarzBootstrapResponse>(body, SerializerOptions);
        return new ZarzSignedSession
        {
            InstallId = current.InstallId,
            SessionId = string.IsNullOrWhiteSpace(refreshed?.SessionId) ? current.SessionId : refreshed.SessionId,
            SessionSecret = string.IsNullOrWhiteSpace(refreshed?.SessionSecret) ? current.SessionSecret : refreshed.SessionSecret,
            ExpiresAt = ParseExpiry(refreshed?.ExpiresAt) ?? current.ExpiresAt
        };
    }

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
