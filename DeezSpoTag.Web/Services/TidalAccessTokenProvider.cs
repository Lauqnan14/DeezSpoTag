using System.Text;
using System.Text.Json;
using DeezSpoTag.Integrations.Tidal;

namespace DeezSpoTag.Web.Services;

public sealed class TidalAccessTokenProvider : ITidalAccessTokenProvider
{
    private const string AuthHost = "auth.tidal.com";
    private const string AuthPath = "v1/oauth2/token";
    private static readonly string[] EncodedClientIdSegments =
    [
        "NkJEU1Jk",
        "cEs5aHFF",
        "QlRnVQ=="
    ];
    private static readonly string[] EncodedClientKeySegments =
    [
        "eGV1UG1Z",
        "N25icFo5",
        "SUliTEFj",
        "UTkzc2hr",
        "YTFWTmhl",
        "VUFxTjZJ",
        "Y3N6alRH",
        "OD0="
    ];

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ITidalCredentialProvider _credentialProvider;
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private string _cachedAccessToken = string.Empty;
    private DateTimeOffset _cachedAccessTokenExpiresUtc = DateTimeOffset.MinValue;
    private string _catalogAccessToken = string.Empty;
    private DateTimeOffset _catalogAccessTokenExpiresUtc = DateTimeOffset.MinValue;
    private string _rejectedPersonalToken = string.Empty;

    public TidalAccessTokenProvider(IHttpClientFactory httpClientFactory, ITidalCredentialProvider credentialProvider)
    {
        _httpClientFactory = httpClientFactory;
        _credentialProvider = credentialProvider;
    }

    public Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
        => GetTokenAsync(applicationOnly: false, cancellationToken);

    // Catalogue application grants must not reuse or replace the user's playback/session token.
    public Task<string> GetCatalogAccessTokenAsync(CancellationToken cancellationToken)
        => GetTokenAsync(applicationOnly: true, cancellationToken);

    private async Task<string> GetTokenAsync(bool applicationOnly, CancellationToken cancellationToken)
    {
        // Keep the existing cache fast path: a slow refresh of one credential role
        // must not hold up a still-usable token for the other role.
        var cached = applicationOnly ? _catalogAccessToken : _cachedAccessToken;
        var expiry = applicationOnly ? _catalogAccessTokenExpiresUtc : _cachedAccessTokenExpiresUtc;
        if (!string.IsNullOrWhiteSpace(cached) && expiry > DateTimeOffset.UtcNow.AddSeconds(60))
        {
            return cached;
        }
        await _tokenGate.WaitAsync(cancellationToken);
        try
        {
            return await GetTokenUnderLockAsync(applicationOnly, cancellationToken);
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    private async Task<string> GetTokenUnderLockAsync(bool applicationOnly, CancellationToken cancellationToken)
    {
        var cached = applicationOnly ? _catalogAccessToken : _cachedAccessToken;
        var expiry = applicationOnly ? _catalogAccessTokenExpiresUtc : _cachedAccessTokenExpiresUtc;
        if (!string.IsNullOrWhiteSpace(cached) && expiry > DateTimeOffset.UtcNow.AddSeconds(60))
        {
            return cached;
        }

        var credentials = await _credentialProvider.GetCredentialsAsync(cancellationToken);
        if (applicationOnly)
        {
            credentials = credentials with { AccessToken = string.Empty, RefreshToken = string.Empty };
        }
        if (!string.IsNullOrWhiteSpace(credentials.AccessToken) && string.IsNullOrWhiteSpace(credentials.RefreshToken))
        {
            if (string.Equals(credentials.AccessToken, _rejectedPersonalToken, StringComparison.Ordinal))
            {
                throw new HttpRequestException("Tidal personal access token was rejected and cannot be refreshed without a refresh token.",
                    null, System.Net.HttpStatusCode.Unauthorized);
            }
            _cachedAccessToken = credentials.AccessToken;
            _cachedAccessTokenExpiresUtc = ReadJwtExpiry(credentials.AccessToken) ?? DateTimeOffset.UtcNow.AddMinutes(1);
            return _cachedAccessToken;
        }

        var (defaultClientId, defaultPartnerKey) = DecodePartnerCredentials();
        var clientId = string.IsNullOrWhiteSpace(credentials.ClientId) ? defaultClientId : credentials.ClientId;
        var partnerKey = string.IsNullOrWhiteSpace(credentials.ClientSecret) ? defaultPartnerKey : credentials.ClientSecret;
        var authValue = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{partnerKey}"));
        var authUrl = new UriBuilder(Uri.UriSchemeHttps, AuthHost) { Path = AuthPath }.Uri;
        using var request = new HttpRequestMessage(HttpMethod.Post, authUrl)
        {
            Content = new FormUrlEncodedContent(BuildTokenRequestFields(credentials, clientId))
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", authValue);
        using var response = await _httpClientFactory.CreateClient().SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var token = ReadString(doc.RootElement, "access_token");
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException("Tidal auth did not return an access token.");
        }
        var expiresIn = ReadInt(doc.RootElement, "expires_in");
        var expires = DateTimeOffset.UtcNow.AddSeconds(expiresIn > 0 ? expiresIn : 300);
        if (applicationOnly)
        {
            _catalogAccessToken = token;
            _catalogAccessTokenExpiresUtc = expires;
        }
        else
        {
            _cachedAccessToken = token;
            _cachedAccessTokenExpiresUtc = expires;
        }
        return token;
    }

    public async Task<bool> RefreshRejectedTokenAsync(string rejectedToken, CancellationToken cancellationToken)
    {
        await _tokenGate.WaitAsync(cancellationToken);
        try
        {
            var applicationOnly = string.Equals(_catalogAccessToken, rejectedToken, StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(rejectedToken);
            var personal = string.Equals(_cachedAccessToken, rejectedToken, StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(rejectedToken);
            if (!applicationOnly && !personal)
            {
                // A request using an older token completed after another request refreshed it.
                return !string.IsNullOrWhiteSpace(_catalogAccessToken) || !string.IsNullOrWhiteSpace(_cachedAccessToken);
            }
            if (applicationOnly)
            {
                _catalogAccessToken = string.Empty;
                _catalogAccessTokenExpiresUtc = DateTimeOffset.MinValue;
            }
            else
            {
                _cachedAccessToken = string.Empty;
                _cachedAccessTokenExpiresUtc = DateTimeOffset.MinValue;
                _rejectedPersonalToken = rejectedToken;
                var credentials = await _credentialProvider.GetCredentialsAsync(cancellationToken);
                if (string.Equals(credentials.AccessToken, rejectedToken, StringComparison.Ordinal)
                    && string.IsNullOrWhiteSpace(credentials.RefreshToken))
                {
                    return false;
                }
            }
            var refreshed = await GetTokenUnderLockAsync(applicationOnly, cancellationToken);
            if (string.Equals(refreshed, rejectedToken, StringComparison.Ordinal))
            {
                if (applicationOnly) _catalogAccessToken = string.Empty;
                else _cachedAccessToken = string.Empty;
                return false;
            }
            return true;
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    public async Task<string> GetCountryCodeAsync(CancellationToken cancellationToken)
        => (await _credentialProvider.GetCredentialsAsync(cancellationToken)).CountryCode;

    public async Task<bool> HasAuthenticatedSessionAsync(CancellationToken cancellationToken)
    {
        var credentials = await _credentialProvider.GetCredentialsAsync(cancellationToken);
        return credentials.CredentialsValid;
    }

    public async Task<bool> ValidateCredentialsAsync(CancellationToken cancellationToken)
    {
        var token = await GetAccessTokenAsync(cancellationToken);
        var countryCode = await GetCountryCodeAsync(cancellationToken);
        var url = $"https://api.tidal.com/v1/tracks/251380836?countryCode={Uri.EscapeDataString(countryCode)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        using var response = await _httpClientFactory.CreateClient().SendAsync(request, cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized
            && await RefreshRejectedTokenAsync(token, cancellationToken))
        {
            using var retry = new HttpRequestMessage(HttpMethod.Get, url);
            retry.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", await GetAccessTokenAsync(cancellationToken));
            using var retried = await _httpClientFactory.CreateClient().SendAsync(retry, cancellationToken);
            return retried.IsSuccessStatusCode;
        }
        return response.IsSuccessStatusCode;
    }

    public void Invalidate()
    {
        // Explicit configuration changes retain the existing synchronous invalidation
        // contract. Request failures use the conditional asynchronous refresh above.
        _cachedAccessToken = string.Empty;
        _cachedAccessTokenExpiresUtc = DateTimeOffset.MinValue;
        _catalogAccessToken = string.Empty;
        _catalogAccessTokenExpiresUtc = DateTimeOffset.MinValue;
    }

    private static DateTimeOffset? ReadJwtExpiry(string token)
    {
        var segments = token.Split('.');
        if (segments.Length < 2)
        {
            return null;
        }

        try
        {
            var payload = segments[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + ((4 - (payload.Length % 4)) % 4), '=');
            using var doc = JsonDocument.Parse(Convert.FromBase64String(payload));
            if (!doc.RootElement.TryGetProperty("exp", out var exp) || !exp.TryGetInt64(out var seconds))
            {
                return null;
            }

            return DateTimeOffset.FromUnixTimeSeconds(seconds);
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return null;
        }
    }

    private static (string ClientId, string PartnerKey) DecodePartnerCredentials()
    {
        var encodedClientId = string.Concat(EncodedClientIdSegments);
        var encodedPartnerKey = string.Concat(EncodedClientKeySegments);
        var clientId = Encoding.UTF8.GetString(Convert.FromBase64String(encodedClientId));
        var partnerKey = Encoding.UTF8.GetString(Convert.FromBase64String(encodedPartnerKey));
        return (clientId, partnerKey);
    }

    private static Dictionary<string, string> BuildTokenRequestFields(TidalOfficialCredentials credentials, string clientId)
    {
        var fields = new Dictionary<string, string> { ["client_id"] = clientId };
        if (!string.IsNullOrWhiteSpace(credentials.RefreshToken))
        {
            fields["grant_type"] = "refresh_token";
            fields["refresh_token"] = credentials.RefreshToken;
        }
        else
        {
            fields["grant_type"] = "client_credentials";
        }
        return fields;
    }

    private static string ReadString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var node))
        {
            return string.Empty;
        }

        return node.ValueKind switch
        {
            JsonValueKind.String => node.GetString() ?? string.Empty,
            JsonValueKind.Number => node.GetRawText(),
            JsonValueKind.True => bool.TrueString,
            JsonValueKind.False => bool.FalseString,
            _ => string.Empty
        };
    }

    private static int ReadInt(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var node))
        {
            return 0;
        }

        if (node.ValueKind == JsonValueKind.Number && node.TryGetInt32(out var value))
        {
            return value;
        }

        if (node.ValueKind == JsonValueKind.String && int.TryParse(node.GetString(), out var parsed))
        {
            return parsed;
        }

        return 0;
    }
}
