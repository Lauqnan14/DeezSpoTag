using DeezSpoTag.Core.Models.Deezer;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Core.Security;
using Microsoft.Extensions.Logging;
using System;
using System.Net;
using System.Net.Security;
using Newtonsoft.Json;

namespace DeezSpoTag.Integrations.Deezer;

public enum DeezerConnectionState
{
    Disconnected,
    Authenticating,
    Connected,
    Failed
}

public sealed class DeezerConnectionStateChangedEventArgs : EventArgs
{
    public DeezerConnectionStateChangedEventArgs(DeezerConnectionState state)
    {
        State = state;
    }

    public DeezerConnectionState State { get; }
}

/// <summary>
/// Centralized session manager for Deezer authentication and cookie management
/// Exact port from deezspotag deezer.ts - manages shared state across all services
/// </summary>
public sealed class DeezerSessionManager : IDisposable
{
    private const string GetUserDataMethod = "deezer.getUserData";
    private const string DeezerScheme = "https";
    private const string DeezerWebHost = "www.deezer.com";
    private const string DeezerRootHost = "deezer.com";
    private const string DeezerMediaHost = "media.deezer.com";
    private const string DefaultCountry = "US";
    private const string DefaultLanguage = "en";
    private const int MaxRetries = 3;
    private static readonly TimeSpan HttpRequestTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);
    private static readonly bool AllowInsecureSsl = string.Equals(
        Environment.GetEnvironmentVariable("DEEZSPOTAG_ALLOW_INSECURE_SSL"),
        "1",
        StringComparison.OrdinalIgnoreCase);
    private readonly ILogger<DeezerSessionManager> _logger;
    private readonly CookieContainer _sharedCookieContainer;
    private readonly Dictionary<string, string> _httpHeaders;
    private readonly Func<DeezSpoTagSettings?> _settingsProvider;
    private readonly Func<HttpMessageHandler>? _httpMessageHandlerFactory;
    private bool _disposed;

    public bool LoggedIn { get; private set; }
    public DeezerUser? CurrentUser { get; private set; }
    public DeezerConnectionState ConnectionState { get; private set; } = DeezerConnectionState.Disconnected;
    public event EventHandler<DeezerConnectionStateChangedEventArgs>? ConnectionStateChanged;
    public List<DeezerUser> Children { get; private set; } = new();
    public IReadOnlyList<string> ChildAccounts { get; private set; } = Array.Empty<string>();
    public int SelectedAccount { get; private set; }
    public string? LastLoginFailureReason { get; private set; }

    public IReadOnlyList<string> GetCountryCandidates()
    {
        var countries = new List<string>(2);
        AddCountryCandidate(countries, ResolveCountry(CurrentUser?.Country));
        AddCountryCandidate(countries, CurrentUser?.Country);
        if (countries.Count == 0)
        {
            countries.Add(DefaultCountry);
        }

        return countries;
    }

    // Shared authentication state
    public CookieContainer CookieContainer => _sharedCookieContainer;
    public Dictionary<string, string> HttpHeaders => _httpHeaders;

    // Gateway API token (shared across all GW calls)
    public string? ApiToken { get; set; }

    // API access token (for public API calls)
    public string? AccessToken { get; set; }

    /// <summary>
    /// The ARL this session was signed in with, read back from the cookie container it was placed
    /// in at login.
    /// <para>
    /// Exposed because the ARL is the durable credential: <see cref="AccessToken"/> is short-lived
    /// and only set when a web session has been established. Anything that needs to re-establish a
    /// session later - the playlist destinations, which cannot rely on a user being present - needs
    /// the ARL, and it is already held here rather than stored a second time.
    /// </para>
    /// </summary>
    public string? Arl
    {
        get
        {
            var cookies = _sharedCookieContainer.GetCookies(new UriBuilder(DeezerScheme, DeezerWebHost).Uri);
            return cookies["arl"]?.Value;
        }
    }

    private const string UserAgent = "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/79.0.3945.130 Safari/537.36";

    public DeezerSessionManager(
        ILogger<DeezerSessionManager> logger,
        Func<DeezSpoTagSettings?> settingsProvider,
        Func<HttpMessageHandler>? httpMessageHandlerFactory = null)
    {
        _logger = logger;
        _sharedCookieContainer = new CookieContainer();
        _settingsProvider = settingsProvider;
        _httpMessageHandlerFactory = httpMessageHandlerFactory;

        // EXACT PORT: Initialize headers like deezspotag deezer.ts constructor
        _httpHeaders = new Dictionary<string, string>
        {
            ["User-Agent"] = UserAgent,
            ["Accept"] = "*/*",
            ["Accept-Charset"] = "utf-8,ISO-8859-1;q=0.7,*;q=0.3",
            ["Content-Type"] = "text/plain;charset=UTF-8",
            ["Connection"] = "keep-alive"
        };

        ApplyLocaleOverride();

        LoggedIn = false;
    }

    /// <summary>
    /// Login using ARL token - EXACT PORT from deezspotag deezer.ts loginViaArl
    /// </summary>
    public async Task<bool> LoginViaArlAsync(
        string arl,
        int child = 0,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(arl))
        {
            _logger.LogWarning("ARL is null or empty");
            SetConnectionState(DeezerConnectionState.Failed);
            return false;
        }

        try
        {
            SetConnectionState(DeezerConnectionState.Authenticating);
            LastLoginFailureReason = null;
            // EXACT PORT: Create and set ARL cookie like deezspotag
            var cookie = new Cookie("arl", arl.Trim(), "/", ".deezer.com")
            {
                HttpOnly = true
            };
            _sharedCookieContainer.Add(cookie);

            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Set ARL cookie: {ArlLength} characters", arl.Trim().Length);
            }

            // Get user data to validate login - this will also set the API token
            var userData = await GetUserDataAsync(cancellationToken);

            // EXACT PORT: Check login validation like deezspotag
            if (userData?.User?.UserId == null || userData.User.UserId == 0)
            {
                _logger.LogWarning("Invalid ARL - USER_ID is null or 0");
                LastLoginFailureReason = "invalid_user";
                LoggedIn = false;
                CurrentUser = null;
                SetConnectionState(DeezerConnectionState.Failed);
                return false;
            }

            InitializePrimaryAccount(userData);
            LoggedIn = true;
            SetConnectionState(DeezerConnectionState.Connected);

            // Family discovery is optional. The primary account is live before this request starts.
            await LoadFamilyAccountsAsync(userData, cancellationToken);
            ChangeAccount(child);
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("Successfully logged in as user: {UserName} (ID: {UserId})",
                    CurrentUser?.Name, CurrentUser?.Id);
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            if (!LoggedIn || CurrentUser is null)
            {
                LoggedIn = false;
                CurrentUser = null;
                SetConnectionState(DeezerConnectionState.Failed);
            }

            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Failed to login with ARL");
            LastLoginFailureReason = "exception";
            LoggedIn = false;
            CurrentUser = null;
            SetConnectionState(DeezerConnectionState.Failed);
            return false;
        }
    }

    /// <summary>
    /// Get user data using Gateway API - EXACT PORT from deezspotag gw.ts get_user_data
    /// This also handles API token extraction
    /// </summary>
    private async Task<DeezerUserData> GetUserDataAsync(CancellationToken cancellationToken = default)
    {
        // EXACT PORT: Call getUserData without token first, then extract token from response
        var response = await GatewayApiCallAsync<DeezerUserData>(
            GetUserDataMethod,
            new { },
            cancellationToken: cancellationToken);

        // EXACT PORT: Extract API token from response like deezspotag
        if (string.IsNullOrEmpty(ApiToken) && response?.CheckForm != null)
        {
            ApiToken = response.CheckForm;
            _logger.LogDebug("Extracted API token from getUserData response");
        }

        return response ?? new DeezerUserData();
    }

    /// <summary>
    /// Gateway API call with shared authentication - EXACT PORT from deezspotag gw.ts api_call
    /// </summary>
    public async Task<T> GatewayApiCallAsync<T>(
        string method,
        object? args = null,
        Dictionary<string, object>? parameters = null,
        CancellationToken cancellationToken = default) where T : class
    {
        var countries = string.Equals(method, GetUserDataMethod, StringComparison.Ordinal)
            ? new[] { ResolveCountry(fallback: null) }
            : GetCountryCandidates();
        Exception? lastFailure = null;
        for (var index = 0; index < countries.Count; index++)
        {
            try
            {
                return await GatewayApiCallForCountryAsync<T>(method, args, parameters, countries[index], cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && index + 1 < countries.Count)
            {
                lastFailure = ex;
                _logger.LogInformation(
                    ex, "Deezer gateway method {Method} was unavailable for country {Country}; retrying country {FallbackCountry}.",
                    method,
                    countries[index],
                    countries[index + 1]);
            }
        }

        throw lastFailure ?? new DeezerGatewayException($"Failed to call {method}");
    }

    public async Task<T> GatewayApiCallForCountryAsync<T>(
        string method,
        object? args,
        Dictionary<string, object>? parameters,
        string country,
        CancellationToken cancellationToken = default) where T : class
    {
        args ??= new { };
        parameters ??= new Dictionary<string, object>();

        // EXACT PORT: Get API token if needed (except for getUserData)
        if (string.IsNullOrEmpty(ApiToken) && method != GetUserDataMethod)
        {
            ApiToken = await GetTokenAsync(cancellationToken);
        }

        var queryParams = new Dictionary<string, object>
        {
            ["api_version"] = "1.0",
            ["api_token"] = method == GetUserDataMethod ? "null" : ApiToken ?? "null",
            ["input"] = "3",
            ["method"] = method,
            ["cid"] = Random.Shared.Next(0, 1_000_000_000)
        };

        // Add additional parameters
        foreach (var param in parameters)
        {
            queryParams[param.Key] = param.Value;
        }

        var url = $"{BuildDeezerWebBaseUrl()}/ajax/gw-light.php?{BuildQueryString(queryParams)}";
        return await ExecuteWithRetryAsync(
            method,
            token => ExecuteGatewayRequestAsync<T>(method, args, url, country, token),
            endpoint => new DeezerGatewayException($"Failed to call {endpoint} after {MaxRetries} retries"),
            cancellationToken);
    }

    /// <summary>
    /// Gateway API call with shared authentication - Alias for GatewayApiCallAsync
    /// </summary>
    public async Task<T> GatewayCallAsync<T>(
        string method,
        object? args = null,
        Dictionary<string, object>? parameters = null,
        CancellationToken cancellationToken = default) where T : class
    {
        return await GatewayApiCallAsync<T>(method, args, parameters, cancellationToken);
    }

    /// <summary>
    /// Public API call with shared authentication - EXACT PORT from deezspotag api.ts call.
    /// The token governs the whole operation: country iteration, retries, the HTTP send
    /// and the response body read all stop when it is cancelled.
    /// </summary>
    public async Task<T> PublicApiCallAsync<T>(
        string endpoint,
        Dictionary<string, object>? args = null,
        CancellationToken cancellationToken = default) where T : class
    {
        var countries = GetCountryCandidates();
        Exception? lastFailure = null;
        for (var index = 0; index < countries.Count; index++)
        {
            try
            {
                return await PublicApiCallForCountryAsync<T>(endpoint, args, countries[index], cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && index + 1 < countries.Count)
            {
                lastFailure = ex;
                _logger.LogInformation(
                    ex, "Deezer public endpoint {Endpoint} was unavailable for country {Country}; retrying country {FallbackCountry}.",
                    LogSanitizer.OneLine(endpoint),
                    LogSanitizer.OneLine(countries[index]),
                    LogSanitizer.OneLine(countries[index + 1]));
            }
        }

        throw lastFailure ?? new InvalidOperationException($"Failed to call {endpoint}");
    }

    internal async Task<T> PublicApiCallForCountryAsync<T>(
        string endpoint,
        Dictionary<string, object>? args,
        string country) where T : class
        => await PublicApiCallForCountryAsync<T>(endpoint, args, country, CancellationToken.None);

    internal async Task<T> PublicApiCallForCountryAsync<T>(
        string endpoint,
        Dictionary<string, object>? args,
        string country,
        CancellationToken cancellationToken) where T : class
    {
        var requestArgs = args == null
            ? new Dictionary<string, object>()
            : new Dictionary<string, object>(args);
        if (!string.IsNullOrEmpty(AccessToken))
        {
            requestArgs["access_token"] = AccessToken;
        }

        var url = $"{BuildDeezerPublicApiBaseUrl()}/{endpoint}";
        var queryString = BuildQueryString(requestArgs);
        if (!string.IsNullOrEmpty(queryString))
        {
            url += $"?{queryString}";
        }

        return await ExecuteWithRetryAsync(
            endpoint,
            token => ExecutePublicRequestAsync<T>(endpoint, url, country, token),
            name => new InvalidOperationException($"Failed to call {name} after {MaxRetries} retries"),
            cancellationToken);
    }

    private async Task<T> ExecuteGatewayRequestAsync<T>(
        string method,
        object args,
        string url,
        string country,
        CancellationToken cancellationToken) where T : class
    {
        using var httpClient = CreateHttpClient(country);
        var json = JsonConvert.SerializeObject(args);
        using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");

        var response = await httpClient.PostAsync(url, content, cancellationToken);
        var responseContent = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError("GW API call failed: {StatusCode} - {Content}", response.StatusCode, responseContent);
            throw new DeezerGatewayException($"GW API call failed: {response.StatusCode}");
        }

        var settings = new JsonSerializerSettings();
        settings.Converters.Add(new StringToBooleanConverter());
        var gwResponse = JsonConvert.DeserializeObject<DeezerGwResponse<T>>(responseContent, settings);
        if (gwResponse == null)
        {
            _logger.LogWarning(
                "GW API returned an unparsable/null payload for {Method}. Raw content length: {Length}",
                method,
                responseContent?.Length ?? 0);
            throw new RetryableApiResponseException($"GW API returned null payload for {method}");
        }

        if (gwResponse.Error != null && HasError(gwResponse.Error))
        {
            await HandleGwErrorAsync(gwResponse.Error);
            throw new RetryableApiResponseException($"Gateway error returned for {method}");
        }

        if (string.IsNullOrEmpty(ApiToken) && method == GetUserDataMethod && gwResponse.Results is DeezerUserData userData)
        {
            ApiToken = userData.CheckForm;
        }

        if (gwResponse.Results == null)
        {
            if (typeof(T) == typeof(Newtonsoft.Json.Linq.JObject))
            {
                var emptyObject = new Newtonsoft.Json.Linq.JObject();
                return emptyObject as T
                    ?? throw new RetryableApiResponseException($"Gateway response missing results for {method}");
            }

            throw new RetryableApiResponseException($"Gateway response missing results for {method}");
        }

        return gwResponse.Results;
    }

    private async Task<T> ExecutePublicRequestAsync<T>(
        string endpoint,
        string url,
        string country,
        CancellationToken cancellationToken = default) where T : class
    {
        using var httpClient = CreateHttpClient(country);
        var response = await httpClient.GetAsync(url, cancellationToken);
        var content = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError("API call failed: {StatusCode} - {Content}", response.StatusCode, content);
            throw new InvalidOperationException($"API call failed: {response.StatusCode}");
        }

        var serializerSettings = new JsonSerializerSettings
        {
            MissingMemberHandling = MissingMemberHandling.Ignore,
            NullValueHandling = NullValueHandling.Ignore
        };

        Newtonsoft.Json.Linq.JObject? root;
        try
        {
            root = Newtonsoft.Json.Linq.JObject.Parse(content);
        }
        catch (JsonException)
        {
            root = null;
        }

        if (root?["error"] is Newtonsoft.Json.Linq.JObject errorObject && errorObject.HasValues)
        {
            var error = errorObject.ToObject<DeezerApiError>() ?? new DeezerApiError
            {
                Message = "Unknown Deezer API error"
            };
            await HandleApiErrorAsync(error);
            throw new RetryableApiResponseException($"API error returned for {endpoint}");
        }

        try
        {
            var directResponse = JsonConvert.DeserializeObject<T>(content, serializerSettings);
            if (!EqualityComparer<T>.Default.Equals(directResponse, default!))
            {
                return directResponse;
            }
        }
        catch (JsonException)
        {
            // Fall through to wrapped response parsing.
        }

        var jsonResponse = JsonConvert.DeserializeObject<DeezerApiResponse<T>>(content, serializerSettings);

        if (jsonResponse?.Error != null)
        {
            await HandleApiErrorAsync(jsonResponse.Error);
            throw new RetryableApiResponseException($"API error returned for {endpoint}");
        }

        if (!EqualityComparer<T>.Default.Equals(jsonResponse!.Data, default!))
        {
            return jsonResponse.Data;
        }

        if (!EqualityComparer<T>.Default.Equals(jsonResponse.Payload, default!))
        {
            return jsonResponse.Payload;
        }

        throw new InvalidOperationException($"Unable to parse response for {endpoint}");
    }

    private async Task<T> ExecuteWithRetryAsync<T>(
        string operationName,
        Func<CancellationToken, Task<T>> operation,
        Func<string, Exception> finalExceptionFactory,
        CancellationToken cancellationToken = default)
    {
        for (var attempt = 1; attempt <= MaxRetries; attempt++)
        {
            try
            {
                return await operation(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Caller cancellation is the caller's answer: rethrow it on every attempt,
                // including the last, and never replace it with a generic failure.
                throw;
            }
            catch (HttpRequestException ex) when (IsRetryableError(ex))
            {
                await HandleRetryableRequestFailureAsync(ex, attempt, cancellationToken);
            }
            catch (TaskCanceledException ex) when (attempt >= MaxRetries)
            {
                // The final timeout stays a timeout, not a generic endpoint failure.
                throw new TimeoutException($"Timed out calling {operationName} after {MaxRetries} attempts.", ex);
            }
            catch (TaskCanceledException ex)
            {
                await HandleRetryableRequestFailureAsync(ex, attempt, cancellationToken);
            }
            catch (RetryableApiResponseException) when (attempt < MaxRetries)
            {
                await Task.Delay(RetryDelay, cancellationToken);
            }
        }

        throw finalExceptionFactory(operationName);
    }

    private async Task HandleRetryableRequestFailureAsync(
        Exception ex,
        int attempt,
        CancellationToken cancellationToken)
    {
        var reason = ex is TaskCanceledException ? "timeout" : "retryable-http-error";
        _logger.LogWarning(ex, "Retryable request failure ({Reason}). Retrying in {RetryDelaySeconds} seconds.", reason, RetryDelay.TotalSeconds);
        if (attempt < MaxRetries)
        {
            await Task.Delay(RetryDelay, cancellationToken);
        }
    }

    private static string BuildQueryString(IEnumerable<KeyValuePair<string, object>> values)
    {
        return string.Join("&", values.Select(kvp => $"{kvp.Key}={Uri.EscapeDataString(kvp.Value.ToString()!)}"));
    }

    public sealed class RetryableApiResponseException : Exception
    {
        public RetryableApiResponseException(string message) : base(message)
        {
        }
    }

    /// <summary>
    /// Get track URLs using media API - EXACT PORT from deezspotag deezer.ts get_tracks_url
    /// </summary>
    public async Task<List<string?>> GetTracksUrlAsync(string[] trackTokens, string format)
    {
        var results = await GetTracksUrlWithStatusAsync(trackTokens, format);
        return results.Select(result => result.Url).ToList();
    }

    /// <summary>
    /// Get track URLs using media API with error codes preserved (for token refresh logic).
    /// </summary>
    public async Task<List<DeezerMediaResult>> GetTracksUrlWithStatusAsync(string[] trackTokens, string format)
    {
        if (trackTokens == null || trackTokens.Length == 0)
            return new List<DeezerMediaResult>();

        if (!HasValidMediaSession())
        {
            _logger.LogError("Not logged in or no license token available");
            return trackTokens.Select(_ => DeezerMediaResult.Empty()).ToList();
        }

        ValidateMediaFormatPermission(format);
        var requestBody = BuildMediaRequestBody(trackTokens, format);
        var countries = GetCountryCandidates();
        for (var index = 0; index < countries.Count; index++)
        {
            try
            {
                var results = await RequestMediaUrlsAsync(trackTokens, format, requestBody, countries[index]);
                if (results.Any(static result => !string.IsNullOrWhiteSpace(result.Url)) || index + 1 >= countries.Count)
                {
                    return results;
                }

                _logger.LogInformation(
                    "Deezer media URL was unavailable for country {Country}; retrying country {FallbackCountry}.",
                    countries[index],
                    countries[index + 1]);
            }
            catch (DeezerException ex) when (ex.ErrorCode == "WrongGeolocation" && index + 1 < countries.Count)
            {
                _logger.LogInformation(
                    ex, "Deezer media was geoblocked for country {Country}; retrying country {FallbackCountry}.",
                    countries[index],
                    countries[index + 1]);
            }
        }

        return trackTokens.Select(_ => DeezerMediaResult.Empty()).ToList();
    }

    private async Task<List<DeezerMediaResult>> RequestMediaUrlsAsync(
        string[] trackTokens,
        string format,
        object requestBody,
        string country)
    {
        try
        {
            using var httpClient = CreateHttpClient(country);
            var json = JsonConvert.SerializeObject(requestBody);
            using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");

            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(
                    "Requesting media URLs for {Count} tracks with format {Format} and country {Country}",
                    trackTokens.Length,
                    format,
                    country);
            }

            var response = await httpClient.PostAsync(BuildDeezerMediaApiUrl(), content);
            var responseContent = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode || !TryParseMediaResponse(responseContent, response, out var mediaResponse))
            {
                return trackTokens.Select(_ => DeezerMediaResult.Empty()).ToList();
            }

            return mediaResponse.Data.Select(MapMediaResult).ToList();
        }
        catch (Exception ex) when (ex is not DeezerException)
        {
            _logger.LogError(ex, "Failed to get media URLs for country {Country}", country);
            return trackTokens.Select(_ => DeezerMediaResult.Empty()).ToList();
        }
    }

    private bool HasValidMediaSession()
    {
        return LoggedIn && CurrentUser != null && !string.IsNullOrEmpty(CurrentUser.LicenseToken);
    }

    private void ValidateMediaFormatPermission(string format)
    {
        if ((format == "FLAC" || format.StartsWith("MP4_RA")) && CurrentUser!.CanStreamLossless != true)
        {
            throw new DeezerException($"User does not have permission to stream {format} format", "WrongLicense");
        }

        if (format == "MP3_320" && CurrentUser!.CanStreamHq != true)
        {
            throw new DeezerException($"User does not have permission to stream {format} format", "WrongLicense");
        }
    }

    private object BuildMediaRequestBody(string[] trackTokens, string format)
    {
        return new
        {
            license_token = CurrentUser!.LicenseToken,
            media = new[]
            {
                new
                {
                    type = "FULL",
                    formats = new[]
                    {
                        new
                        {
                            cipher = "BF_CBC_STRIPE",
                            format
                        }
                    }
                }
            },
            track_tokens = trackTokens
        };
    }

    private bool TryParseMediaResponse(
        string responseContent,
        HttpResponseMessage response,
        out DeezerMediaResponse mediaResponse)
    {
        mediaResponse = JsonConvert.DeserializeObject<DeezerMediaResponse>(responseContent) ?? new DeezerMediaResponse();
        if (response.IsSuccessStatusCode && mediaResponse.Data != null)
        {
            return true;
        }

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError("Media API request failed: {StatusCode} - {Content}", response.StatusCode, responseContent);
        }
        else
        {
            _logger.LogError("Invalid media API response: {Response}", responseContent);
        }

        return false;
    }

    private DeezerMediaResult MapMediaResult(DeezerMediaData data)
    {
        if (TryGetMediaErrorResult(data, out var errorResult))
        {
            return errorResult;
        }

        if (data.Media?.Count > 0 && data.Media[0].Sources?.Count > 0)
        {
            var url = data.Media[0].Sources[0].Url;
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Got media URL: {Url}", url);
            }
            return new DeezerMediaResult { Url = url };
        }

        _logger.LogWarning("No media URL available for track");
        return DeezerMediaResult.Empty();
    }

    private bool TryGetMediaErrorResult(DeezerMediaData data, out DeezerMediaResult result)
    {
        result = DeezerMediaResult.Empty();
        if (data.Errors == null || data.Errors.Count == 0)
        {
            return false;
        }

        var error = data.Errors[0];
        _logger.LogWarning("Media API error for track: Code {Code}, Message: {Message}", error.Code, error.Message);
        if (error.Code == 2002)
        {
            throw new DeezerException($"Track not available in country: {CurrentUser!.Country}", "WrongGeolocation");
        }

        result = new DeezerMediaResult
        {
            Url = null,
            ErrorCode = error.Code,
            ErrorMessage = error.Message
        };
        return true;
    }

    private void InitializePrimaryAccount(DeezerUserData userData)
    {
        Children.Clear();
        Children.Add(BuildPrimaryChild(userData.User));
        UpdateChildAccounts();
        ChangeAccount(0);
    }

    private async Task LoadFamilyAccountsAsync(
        DeezerUserData userData,
        CancellationToken cancellationToken)
    {
        var user = userData.User;
        var multiAccount = user?.MultiAccount;
        var isFamily = user is not null
            && multiAccount?.Enabled == true
            && !multiAccount.IsSubAccount;
        if (!isFamily)
        {
            return;
        }

        try
        {
            var familyAccounts = await GetFamilyChildAccountsAsync(user!, cancellationToken);
            if (familyAccounts.Count == 0)
            {
                return;
            }

            Children.Clear();
            Children.AddRange(familyAccounts);
            UpdateChildAccounts();
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogInformation(ex, "Deezer family account discovery was cancelled after the primary account connected.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to get child accounts");
        }
    }

    private async Task<List<DeezerUser>> GetFamilyChildAccountsAsync(
        GwUser user,
        CancellationToken cancellationToken)
    {
        var childAccounts = await GatewayApiCallAsync<List<GwChildAccount>>(
            "deezer.getChildAccounts",
            cancellationToken: cancellationToken);
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug("Retrieved {Count} child accounts", childAccounts.Count);
        }

        return childAccounts
            .Where(static child => child.ExtraFamily?.IsLoggableAs == true)
            .Select(child => BuildFamilyChild(user, child))
            .ToList();
    }

    private DeezerUser BuildFamilyChild(GwUser user, GwChildAccount child)
    {
        return new DeezerUser
        {
            Id = child.UserId.ToString(),
            Name = child.BlogName ?? string.Empty,
            Picture = child.UserPicture ?? string.Empty,
            LicenseToken = user.Options?.LicenseToken ?? string.Empty,
            CanStreamHq = user.Options?.WebHq == true || user.Options?.MobileHq == true,
            CanStreamLossless = user.Options?.WebLossless == true || user.Options?.MobileLossless == true,
            Country = NormalizeCountryCode(user.Options?.LicenseCountry, DefaultCountry),
            Language = ResolveLanguage(user.Setting?.Global?.Language),
            LovedTracksId = child.LovedTracksId ?? string.Empty
        };
    }

    private DeezerUser BuildPrimaryChild(GwUser? user)
    {
        return new DeezerUser
        {
            Id = (user?.UserId ?? 0).ToString(),
            Name = user?.BlogName ?? string.Empty,
            Picture = user?.UserPicture ?? string.Empty,
            LicenseToken = user?.Options?.LicenseToken ?? string.Empty,
            CanStreamHq = user?.Options?.WebHq == true || user?.Options?.MobileHq == true,
            CanStreamLossless = user?.Options?.WebLossless == true || user?.Options?.MobileLossless == true,
            Country = NormalizeCountryCode(user?.Options?.LicenseCountry, DefaultCountry),
            Language = ResolveLanguage(user?.Setting?.Global?.Language)
        };
    }

    /// <summary>
    /// Change active account - EXACT PORT from deezspotag deezer.ts changeAccount
    /// </summary>
    public void ChangeAccount(int childIndex)
    {
        if (Children.Count == 0) return;

        if (childIndex >= Children.Count)
            childIndex = 0;

        CurrentUser = Children[childIndex];
        SelectedAccount = childIndex;

        // EXACT PORT: Set language header like deezspotag
        var lang = CurrentUser.Language?.Replace("[^0-9A-Za-z *,-.;=]", "");
        if (!string.IsNullOrEmpty(lang))
        {
            lang = (lang.Length > 2 && lang[2] == '-')
                ? lang.Substring(0, 5)
                : lang.Substring(0, Math.Min(2, lang.Length));

            _httpHeaders["Accept-Language"] = lang;
        }

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug("Changed to account: {UserName} (Index: {Index})", CurrentUser.Name, SelectedAccount);
        }
    }

    /// <summary>
    /// Create HTTP client with shared cookies and headers
    /// </summary>
    private HttpClient CreateHttpClient(string? countryOverride = null)
    {
        var httpClient = new HttpClient(CreateHttpMessageHandler())
        {
            Timeout = HttpRequestTimeout
        };

        var headers = new Dictionary<string, string>(_httpHeaders, StringComparer.OrdinalIgnoreCase);
        var language = ResolveLanguage(CurrentUser?.Language);
        var country = NormalizeCountryCode(countryOverride, ResolveCountry(CurrentUser?.Country));
        headers["Content-Language"] = $"{language}-{country}";
        headers["Accept-Language"] = $"{language}-{country},{language};q=0.9,en-US;q=0.8,en;q=0.7";

        foreach (var header in headers)
        {
            httpClient.DefaultRequestHeaders.TryAddWithoutValidation(header.Key, header.Value);
        }

        return httpClient;
    }

    private HttpMessageHandler CreateHttpMessageHandler()
    {
        if (_httpMessageHandlerFactory is not null)
        {
            return _httpMessageHandlerFactory();
        }

        return new HttpClientHandler
        {
            CookieContainer = _sharedCookieContainer,
            ServerCertificateCustomValidationCallback = static (message, cert, chain, errors) =>
                errors == SslPolicyErrors.None || AllowInsecureSsl
        };
    }

    private void ApplyLocaleOverride()
    {
        var language = ResolveLanguage(CurrentUser?.Language);
        var country = ResolveCountry(CurrentUser?.Country);

        _httpHeaders["Content-Language"] = $"{language}-{country}";
        _httpHeaders["Accept-Language"] = $"{language}-{country},{language};q=0.9,en-US;q=0.8,en;q=0.7";
    }

    private string ResolveCountry(string? fallback)
    {
        var settings = _settingsProvider?.Invoke();
        var overrideCountry = Environment.GetEnvironmentVariable("DEEZER_COUNTRY");
        if (!string.IsNullOrWhiteSpace(settings?.DeezerCountry))
        {
            return NormalizeCountryCode(settings.DeezerCountry, fallback ?? DefaultCountry);
        }

        if (!string.IsNullOrWhiteSpace(overrideCountry))
        {
            return NormalizeCountryCode(overrideCountry, fallback ?? DefaultCountry);
        }

        return NormalizeCountryCode(fallback, DefaultCountry);
    }

    private static void AddCountryCandidate(List<string> countries, string? country)
    {
        var normalized = NormalizeCountryCode(country, fallback: string.Empty);
        if (!string.IsNullOrWhiteSpace(normalized)
            && !countries.Contains(normalized, StringComparer.OrdinalIgnoreCase))
        {
            countries.Add(normalized);
        }
    }

    private static string NormalizeCountryCode(string? country, string fallback)
    {
        var normalized = country?.Trim().ToUpperInvariant() ?? string.Empty;
        if (normalized.Length == 2 && normalized.All(char.IsLetter))
        {
            return normalized;
        }

        var normalizedFallback = fallback?.Trim().ToUpperInvariant() ?? string.Empty;
        return normalizedFallback.Length == 2 && normalizedFallback.All(char.IsLetter)
            ? normalizedFallback
            : string.Empty;
    }

    private string ResolveLanguage(string? fallback)
    {
        var settings = _settingsProvider?.Invoke();
        var overrideLanguage = Environment.GetEnvironmentVariable("DEEZER_LANGUAGE");
        if (!string.IsNullOrWhiteSpace(settings?.DeezerLanguage))
        {
            return settings.DeezerLanguage;
        }

        if (!string.IsNullOrWhiteSpace(overrideLanguage))
        {
            return overrideLanguage;
        }

        return !string.IsNullOrWhiteSpace(fallback) ? fallback : DefaultLanguage;
    }

    public string? GetCookieValue(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var deezerUris = new[]
        {
            new Uri(BuildDeezerWebBaseUrl()),
            new Uri(BuildDeezerRootBaseUrl())
        };

        var cookie = deezerUris
            .Select(uri => _sharedCookieContainer.GetCookies(uri)[name])
            .FirstOrDefault(cookie => cookie != null && !string.IsNullOrEmpty(cookie.Value));
        if (cookie != null)
        {
            return cookie.Value;
        }

        return null;
    }

    /// <summary>
    /// Get API token - EXACT PORT from deezspotag gw.ts _get_token
    /// </summary>
    private async Task<string> GetTokenAsync(CancellationToken cancellationToken = default)
    {
        var userData = await GetUserDataAsync(cancellationToken);
        return userData?.CheckForm ?? "";
    }

    /// <summary>
    /// Handle Gateway API errors - EXACT PORT from deezspotag gw.ts error handling
    /// </summary>
    private async Task HandleGwErrorAsync(object error)
    {
        var errorJson = JsonConvert.SerializeObject(error);
        if (errorJson.Contains("No song data", StringComparison.OrdinalIgnoreCase))
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Deezer GW missing track data: {Error}", errorJson);
            }
        }
        else
        {
            _logger.LogError("Deezer GW Error: {Error}", errorJson);
        }

        // EXACT PORT: Handle invalid token errors like deezspotag/refreezer
        if (errorJson.Contains("invalid api token", StringComparison.OrdinalIgnoreCase) ||
            errorJson.Contains("Invalid CSRF token", StringComparison.OrdinalIgnoreCase) ||
            errorJson.Contains("VALID_TOKEN_REQUIRED", StringComparison.OrdinalIgnoreCase))
        {
            ApiToken = await GetTokenAsync();
            return; // Retry will happen in calling method
        }

        throw new DeezerGatewayException($"GW API Error: {errorJson}");
    }

    /// <summary>
    /// Handle Public API errors - EXACT PORT from deezspotag api.ts error handling
    /// </summary>
    private async Task HandleApiErrorAsync(DeezerApiError error)
    {
        _logger.LogError("Deezer API Error: Code {Code}, Message: {Message}", error.Code, error.Message);

        // EXACT PORT: Handle rate limits like deezspotag
        switch (error.Code)
        {
            case 4:
            case 700:
                await Task.Delay(5000);
                break;
            default:
                throw new InvalidOperationException($"API Error: {error.Code} - {error.Message}");
        }
    }

    private static bool HasError(object error)
    {
        if (error == null) return false;

        if (error is Newtonsoft.Json.Linq.JArray array)
        {
            return array.Count > 0;
        }

        if (error is Newtonsoft.Json.Linq.JObject obj)
        {
            return obj.Count > 0;
        }

        if (error is Dictionary<string, object> dict)
        {
            return dict.Count > 0;
        }

        return false;
    }

    private static bool IsRetryableError(HttpRequestException ex)
    {
        var message = ex.Message.ToLower();
        return message.Contains("timeout") ||
               message.Contains("connection") ||
               message.Contains("network") ||
               message.Contains("reset");
    }

    private void SetConnectionState(DeezerConnectionState state)
    {
        if (ConnectionState == state)
        {
            return;
        }

        ConnectionState = state;
        ConnectionStateChanged?.Invoke(this, new DeezerConnectionStateChangedEventArgs(state));
    }

    /// <summary>
    /// Logout and clear session
    /// </summary>
    public async Task LogoutAsync()
    {
        LoggedIn = false;
        CurrentUser = null;
        Children.Clear();
        UpdateChildAccounts();
        SelectedAccount = 0;
        ApiToken = null;
        AccessToken = null;
        SetConnectionState(DeezerConnectionState.Disconnected);

        // Clear cookies
        foreach (Cookie cookie in _sharedCookieContainer.GetCookies(new Uri(BuildDeezerWebBaseUrl())))
        {
            cookie.Expired = true;
        }

        _logger.LogDebug("User logged out and session cleared");
        await Task.CompletedTask;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _logger.LogDebug("DeezerSessionManager disposed");
        GC.SuppressFinalize(this);
    }

    private static string BuildDeezerWebBaseUrl()
        => new UriBuilder(DeezerScheme, DeezerWebHost).Uri.ToString().TrimEnd('/');

    private static string BuildDeezerRootBaseUrl()
        => new UriBuilder(DeezerScheme, DeezerRootHost).Uri.ToString().TrimEnd('/');

    private static string BuildDeezerPublicApiBaseUrl()
        => new UriBuilder(DeezerScheme, "api.deezer.com").Uri.ToString().TrimEnd('/');

    private static string BuildDeezerMediaApiUrl()
        => new UriBuilder(DeezerScheme, DeezerMediaHost) { Path = "/v1/get_url" }.Uri.ToString();

    private void UpdateChildAccounts()
    {
        ChildAccounts = Children
            .Select(child => child.Name ?? string.Empty)
            .ToArray();
    }
}

/// <summary>
/// Response models for shared use
/// </summary>
public class DeezerGwResponse<T>
{
    public T Results { get; set; } = default!;
    public object Error { get; set; } = new object();
}

public class DeezerApiResponse<T>
{
    public T? Data { get; set; }
    public T? Payload { get; set; }
    public DeezerApiError? Error { get; set; }
}

public class DeezerApiError
{
    public int Code { get; set; }
    public string Message { get; set; } = "";
}

public class DeezerMediaResponse
{
    public List<DeezerMediaData> Data { get; set; } = new();
}

public class DeezerMediaData
{
    public List<DeezerMediaError>? Errors { get; set; }
    public List<DeezerMedia>? Media { get; set; }
}

public class DeezerMediaError
{
    public int Code { get; set; }
    public string Message { get; set; } = "";
}

public class DeezerMedia
{
    public List<DeezerMediaSource> Sources { get; set; } = new();
}

public class DeezerMediaSource
{
    public string Url { get; set; } = "";
}

public class DeezerMediaResult
{
    public string? Url { get; set; }
    public int? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }

    public static DeezerMediaResult Empty()
    {
        return new DeezerMediaResult { Url = null, ErrorCode = null, ErrorMessage = null };
    }
}

public class DeezerException : Exception
{
    public string ErrorCode { get; }

    public DeezerException(string message, string errorCode) : base(message)
    {
        ErrorCode = errorCode;
    }
}

public class StringToBooleanConverter : JsonConverter<bool>
{
    public override bool ReadJson(JsonReader reader, Type objectType, bool existingValue, bool hasExistingValue, JsonSerializer serializer)
    {
        if (reader.TokenType == JsonToken.String)
        {
            var stringValue = reader.Value?.ToString();
            return stringValue == "1" || stringValue?.ToLower() == "true";
        }

        if (reader.TokenType == JsonToken.Boolean)
        {
            return (bool)reader.Value!;
        }

        if (reader.TokenType == JsonToken.Integer)
        {
            return Convert.ToInt32(reader.Value) != 0;
        }

        return false;
    }

    public override void WriteJson(JsonWriter writer, bool value, JsonSerializer serializer)
    {
        writer.WriteValue(value);
    }
}
