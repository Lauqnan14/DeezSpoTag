// Ported (single-account subset) from amcore-hiro-go v1.2.0 client.go:
// Dispatch, FPS certificate, FetchKey, DeveloperToken, MediaUserToken,
// CDN headers, and store-request retries. The upstream multi-account
// Manager, request gate, lease lifecycle, lyrics, and AMP fallback scraper
// are intentionally not ported; DeezSpoTag keeps its existing catalog and
// lyrics paths. SyngUp/amcore-hiro-go commit
// b7345e4325ddd281b621d4f9f2cde5058dc361b0. Modified 2026-12-12: translated
// from Go to C#. Upstream is licensed under the GNU AGPL v3; see
// LICENSE.amcore-hiro-go.txt in the sibling FairPlay directory.

using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using DeezSpoTag.Services.Download.Apple.FairPlay;

namespace DeezSpoTag.Services.Download.Apple.Account;

/// <summary>Apple refused the asset for this storefront/region.</summary>
public sealed class AppleRegionalUnavailableException(string message, Exception? inner = null)
    : InvalidOperationException(message, inner);

/// <summary>Parsed subPlaybackDispatch response.</summary>
public sealed record AppleDispatchResult(string MasterUrl, byte[]? InlineCkc, string Title, Dictionary<string, object?> Raw);

/// <summary>Unwrapped FairPlay key material from /music/fps.</summary>
public sealed record AppleFairPlayKeyMaterial(AppleFairPlayKey Key, string KeyUri, byte[] Ckc);

/// <summary>Media-user-token with refresh timestamps.</summary>
public sealed record AppleMediaUserToken(string Token, DateTimeOffset RefreshedAt, DateTimeOffset NextRefreshAt);

/// <summary>
/// Single-account Apple Music protocol client backed by a provisioned store
/// profile and authenticated store session. Safe for concurrent use.
/// </summary>
public sealed class AppleNativeAccountClient
{
    public const string PlayHost = "https://play.itunes.apple.com";
    public const string FpsUrl = PlayHost + "/WebObjects/MZPlay.woa/music/fps";
    public const string FpsCertUrl = "https://s.mzstatic.com/skdtool_2021_certbundle.bin";
    public const string DispatchUrl = PlayHost + "/WebObjects/MZPlay.woa/wa/subPlaybackDispatch";

    private static readonly TimeSpan MediaTokenTtl = TimeSpan.FromHours(12);
    private const int StoreMaxRetries = 2;

    private readonly AppleAccountStoreClient _store;
    private readonly AppleAccountStoreSession _session;
    private readonly HttpClient _http;
    private readonly string? _stateDir;
    private readonly string? _certPath;
    private readonly string? _sessionPath;

    private readonly SemaphoreSlim _certLock = new(1, 1);
    private byte[]? _certDer;
    private Task<byte[]>? _certFlight;

    private readonly object _tokenLock = new();
    private string _mediaToken = string.Empty;
    private string _apiToken = string.Empty;
    private double _apiTokenExp;
    private DateTimeOffset _tokFetched = DateTimeOffset.MinValue;
    private DateTimeOffset _tokExpires = DateTimeOffset.MinValue;
    private Task<AppleMediaUserToken>? _tokenFlight;
    private string _regionCache = string.Empty;

    public AppleNativeAccountClient(
        HttpClient httpClient,
        AppleAccountDeviceProfile profile,
        AppleAccountStoreSession session,
        string? stateDir = null,
        string? certPath = null,
        HttpClient? noRedirectClient = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(session);
        _http = httpClient ?? new HttpClient(new HttpClientHandler()) { Timeout = TimeSpan.FromSeconds(30) };
        _store = new AppleAccountStoreClient(_http, profile, noRedirectClient);
        _session = session;
        _stateDir = stateDir;
        _certPath = certPath;
        if (stateDir is not null)
        {
            var candidate = Path.Combine(stateDir, "session.json");
            _sessionPath = File.Exists(candidate) ? candidate : Path.Combine(stateDir, "store.json");
        }

        if (session.Guid.Length == 0 && profile.Guid.Length > 0)
        {
            session.Guid = profile.Guid;
        }

        if (session.MediaUserToken.Trim().Length > 0)
        {
            _mediaToken = session.MediaUserToken.Trim();
            if (session.MediaUserTokenAcquiredAt > 0)
            {
                _tokFetched = DateTimeOffset.FromUnixTimeMilliseconds((long)(session.MediaUserTokenAcquiredAt * 1000));
            }

            if (AppleAccountAmpTokenStoreClient.IsApiTokenFresh(
                    session.ApiToken, session.ApiTokenExpiresAt, DateTimeOffset.UtcNow,
                    AppleAccountStoreClient.DefaultTokenExpirySkew))
            {
                _apiToken = session.ApiToken.Trim();
                _apiTokenExp = session.ApiTokenExpiresAt;
            }
        }
    }

    // Small forwarding shim so the static freshness helper stays on the store client type.
    private static class AppleAccountAmpTokenStoreClient
    {
        internal static bool IsApiTokenFresh(string token, double expiresAt, DateTimeOffset now, TimeSpan skew)
            => AppleAccountStoreClient.IsApiTokenFresh(token, expiresAt, now, skew);
    }

    /// <summary>Loads device.json and session.json (falling back to store.json) from a state directory.</summary>
    public static AppleNativeAccountClient OpenStateDir(string stateDir, HttpClient httpClient, HttpClient? noRedirectClient = null)
    {
        AppleAccountDeviceProfile profile;
        try
        {
            profile = AppleAccountDeviceProfile.LoadProfile(Path.Combine(stateDir, "device.json"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException($"amcore: load device.json: {ex.Message}", ex);
        }

        var sessionPath = Path.Combine(stateDir, "session.json");
        if (!File.Exists(sessionPath))
        {
            sessionPath = Path.Combine(stateDir, "store.json");
        }

        AppleAccountStoreSession session;
        try
        {
            session = AppleAccountStoreSession.LoadStoreSession(sessionPath);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException($"amcore: load session: {ex.Message}", ex);
        }

        var client = new AppleNativeAccountClient(httpClient, profile, session, stateDir, null, noRedirectClient);
        return client;
    }

    /// <summary>Returns the underlying device profile.</summary>
    public AppleAccountDeviceProfile? Profile() => _store.Profile();

    /// <summary>Returns the underlying store session.</summary>
    public AppleAccountStoreSession Session() => _session;

    /// <summary>Returns the underlying store client.</summary>
    public AppleAccountStoreClient StoreClient() => _store;

    /// <summary>Returns the 111-char device GUID (or fallback store GUID).</summary>
    public string EffectiveGuid()
    {
        var profile = _store.Profile();
        if (profile is not null && profile.Guid.Length > 0)
        {
            return profile.Guid;
        }

        if (_session.Guid.Length > 0)
        {
            return _session.Guid;
        }

        return profile?.StoreID() ?? string.Empty;
    }

    /// <summary>
    /// Returns the 2-letter lowercase region derived from the session/profile
    /// storefront, falling back to "us".
    /// </summary>
    public string Region()
    {
        lock (_tokenLock)
        {
            if (_regionCache.Length > 0)
            {
                return _regionCache;
            }
        }

        var region = AppleAccountStorefront.RegionFromStorefront(_session.Storefront);
        if (region.Length == 0)
        {
            region = AppleAccountStorefront.RegionFromStorefront(_store.Profile()?.Storefront);
        }

        if (region.Length == 0)
        {
            region = "us";
        }

        lock (_tokenLock)
        {
            _regionCache = region;
        }

        return region;
    }

    /// <summary>
    /// Returns the DER-encoded FPS certificate bundle from the explicit cert
    /// path, the state-dir cache, or Apple's CDN (cached atomically).
    /// Concurrent cold-start fetches are deduplicated.
    /// </summary>
    public async Task<byte[]> FpsCertificateAsync(CancellationToken cancellationToken = default)
    {
        Task<byte[]> flight;
        await _certLock.WaitAsync(cancellationToken);
        try
        {
            if (_certDer is { Length: > 0 })
            {
                return (byte[])_certDer.Clone();
            }

            if (_certFlight is not null)
            {
                flight = _certFlight;
            }
            else
            {
                flight = LoadFpsCertificateWithCacheAsync();
                _certFlight = flight;
            }
        }
        finally
        {
            _certLock.Release();
        }

        var loaded = await flight.WaitAsync(cancellationToken);
        return loaded;
    }

    private async Task<byte[]> LoadFpsCertificateWithCacheAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var loaded = await LoadFpsCertificateAsync(timeout.Token);
            lock (_certLock)
            {
                if (loaded.Length > 0)
                {
                    _certDer = (byte[])loaded.Clone();
                }

                _certFlight = null;
            }

            return loaded;
        }
        catch
        {
            lock (_certLock)
            {
                _certFlight = null;
            }

            throw;
        }
    }

    private async Task<byte[]> LoadFpsCertificateAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrEmpty(_certPath))
        {
            var raw = await File.ReadAllBytesAsync(_certPath, cancellationToken);
            ValidateFpsCertificate(raw, _certPath);
            return raw;
        }

        string? cachePath = null;
        if (!string.IsNullOrEmpty(_stateDir))
        {
            cachePath = Path.Combine(_stateDir, "fps_cert.der");
            if (File.Exists(cachePath))
            {
                var cached = await File.ReadAllBytesAsync(cachePath, cancellationToken);
                if (cached.Length > 0 && IsValidFpsCertificate(cached))
                {
                    return cached;
                }
            }
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, FpsCertUrl);
        request.Headers.TryAddWithoutValidation("User-Agent", AppleAccountDeviceProfile.DefaultAgent);
        using var response = await _http.SendAsync(request, cancellationToken);
        if ((int)response.StatusCode != 200)
        {
            throw new InvalidOperationException($"amcore: fetch FPS cert HTTP {(int)response.StatusCode}");
        }

        var rawBytes = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        if (rawBytes.Length > 1 << 20)
        {
            rawBytes = rawBytes[..(1 << 20)];
        }

        ValidateFpsCertificate(rawBytes, "fetched FPS cert");
        if (cachePath is not null)
        {
            try
            {
                AppleAccountDeviceProfile.WriteFileAtomic(cachePath, rawBytes, 384);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Cache write is best-effort.
            }
        }

        return rawBytes;
    }

    private static void ValidateFpsCertificate(byte[] raw, string label)
    {
        try
        {
            var leaf = AppleFairPlaySpcContainer.SelectLeafCert(raw);
            leaf.Certificate.Dispose();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException($"amcore: validate cert {label}: {ex.Message}", ex);
        }
    }

    private static bool IsValidFpsCertificate(byte[] raw)
    {
        try
        {
            var leaf = AppleFairPlaySpcContainer.SelectLeafCert(raw);
            leaf.Certificate.Dispose();
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    private static bool IsRetryableStoreStatus(int status)
        => status is 408 or 429 or 500 or 502 or 503 or 504;

    private static TimeSpan DefaultRetryBackoff(int attempt)
        => TimeSpan.FromMilliseconds(attempt >= 1 ? 750 : 250) + TimeSpan.FromMilliseconds(Random.Shared.Next(0, 125));

    private static TimeSpan RetryDelay(HttpResponseHeaders headers)
    {
        if (headers.TryGetValues("Retry-After", out var values))
        {
            var value = values.FirstOrDefault()?.Trim() ?? string.Empty;
            if (int.TryParse(value,out var seconds) && seconds >= 0)
            {
                return TimeSpan.FromSeconds(seconds);
            }

            if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date))
            {
                var delay = date - DateTimeOffset.UtcNow;
                return delay > TimeSpan.Zero ? delay : TimeSpan.Zero;
            }
        }

        return TimeSpan.FromSeconds(1);
    }

    private async Task<(int Status, HttpResponseHeaders Headers, byte[] Body)> DoStoreRequestAsync(
        string method, string rawUrl, IReadOnlyDictionary<string, string>? extraHeaders,
        byte[]? body, AppleStoreRequestOptions options, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            int status;
            HttpResponseHeaders headers;
            byte[] respBody;
            using (var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                requestTimeout.CancelAfter(TimeSpan.FromSeconds(30));
                try
                {
                    (status, headers, respBody) = await _store.RequestWithOptionsAsync(
                        _session, method, rawUrl, extraHeaders, body, options, requestTimeout.Token);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (attempt < StoreMaxRetries && IsRetryableTransportError(ex))
                {
                    await Task.Delay(DefaultRetryBackoff(attempt), cancellationToken);
                    continue;
                }
            }

            if (status == 429)
            {
                if (attempt >= StoreMaxRetries)
                {
                    return (status, headers, respBody);
                }

                await Task.Delay(RetryDelay(headers), cancellationToken);
                continue;
            }

            if (IsRetryableStoreStatus(status) && attempt < StoreMaxRetries)
            {
                await Task.Delay(DefaultRetryBackoff(attempt), cancellationToken);
                continue;
            }

            return (status, headers, respBody);
        }
    }

    private static bool IsRetryableTransportError(Exception exception)
    {
        if (exception is OperationCanceledException)
        {
            return false;
        }

        // Certificate/authentication failures are not transient.
        var current = exception;
        while (current is not null)
        {
            if (current is System.Security.Authentication.AuthenticationException)
            {
                return false;
            }

            current = current.InnerException;
        }

        return exception is HttpRequestException or IOException;
    }

    /// <summary>
    /// Posts a subPlaybackDispatch request with a fresh sbsync packet and
    /// returns the master HLS URL and optional inline CKC.
    /// </summary>
    public async Task<AppleDispatchResult> DispatchAsync(string adamId, CancellationToken cancellationToken = default)
    {
        if (!ulong.TryParse(_session.Dsid.Trim(), out var dsid))
        {
            throw new InvalidOperationException($"amcore: invalid session dsid \"{_session.Dsid}\"");
        }

        var guid = EffectiveGuid();
        var machineId18 = AppleFairPlaySbsync.MachineId18FromGuid(guid);
        var profile = _store.Profile()
            ?? throw new InvalidOperationException("amcore: store profile required for dispatch");

        Dictionary<string, object?>? doc = null;
        var status = 0;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var packet = AppleFairPlaySbsync.GenerateSbsync(
                dsid, AppleFairPlaySbsync.SyncTypeTrack, profile.State.ProfileData, machineId18);
            var body = AppleFairPlayDispatch.BuildDispatchBody(guid, adamId, packet, null);
            (status, _, var respBody) = await DoStoreRequestAsync(
                "POST", DispatchUrl,
                new Dictionary<string, string>
                {
                    ["Content-Type"] = "application/x-apple-plist",
                    ["Accept"] = "*/*",
                },
                body, new AppleStoreRequestOptions(), cancellationToken);
            if (status != 200)
            {
                if (AppleAccountSessionStatus.ClassifySessionFailure(status, null) is { } failure)
                {
                    throw new AppleSessionExpiredException($"account: store session expired: subPlaybackDispatch {failure.Reason}");
                }

                throw new InvalidOperationException($"amcore: subPlaybackDispatch HTTP {status}");
            }

            doc = AppleFairPlayPlist.UnmarshalXmlDict(respBody);
            if (attempt == 0 && AppleFairPlayDispatch.IsAmdClockRetryable(doc))
            {
                continue;
            }

            break;
        }

        string masterUrl;
        try
        {
            masterUrl = AppleFairPlayDispatch.DispatchPlaylistUrl(doc);
        }
        catch (InvalidOperationException ex)
        {
            if (AppleAccountSessionStatus.IsDeviceLimitDoc(doc))
            {
                throw new AppleDeviceLimitReachedException($"account: device slot limit reached (3058): subPlaybackDispatch {ex.Message}");
            }

            if (AppleAccountSessionStatus.ClassifySessionFailure(status, doc) is { } failure)
            {
                throw new AppleSessionExpiredException(
                    $"account: store session expired: {AppleFairPlayDispatch.FormatDispatchFailure(doc, failure.Reason)}");
            }

            var message = $"amcore: {AppleFairPlayDispatch.FormatDispatchFailure(doc, ex.Message)}";
            if (IsRegionalRefusalDoc(doc))
            {
                throw new AppleRegionalUnavailableException(message);
            }

            throw new InvalidOperationException(message, ex);
        }

        byte[]? inlineCkc = null;
        try
        {
            inlineCkc = AppleFairPlayDispatch.DispatchCkc(doc);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            inlineCkc = null;
        }

        return new AppleDispatchResult(masterUrl, inlineCkc, ExtractTrackTitle(doc), doc!);
    }

    private static bool IsRegionalRefusalDoc(Dictionary<string, object?>? doc)
    {
        if (doc is null)
        {
            return false;
        }

        foreach (var key in new[] { "failureType", "errorCode", "status" })
        {
            var value = AppleAccountSessionStatus.CleanCode(doc.GetValueOrDefault(key));
            if (value is "3076" or "3077" or "3046" or "-1002")
            {
                return true;
            }
        }

        return false;
    }

    private static string ExtractTrackTitle(Dictionary<string, object?> doc)
    {
        Dictionary<string, object?>? item = null;
        if (doc.TryGetValue("songList", out var listValue) && listValue is List<object?> list && list.Count > 0)
        {
            item = list[0] as Dictionary<string, object?>;
        }

        Dictionary<string, object?>? metadata = null;
        if (item is not null && item.TryGetValue("metadata", out var metaValue))
        {
            metadata = metaValue as Dictionary<string, object?>;
        }

        foreach (var container in new[] { metadata, item, doc })
        {
            if (container is null)
            {
                continue;
            }

            foreach (var key in new[] { "itemName", "songName", "name", "title" })
            {
                if (container.TryGetValue(key, out var value) && value is string text && !string.IsNullOrWhiteSpace(text))
                {
                    return text.Trim();
                }
            }
        }

        return string.Empty;
    }

    /// <summary>Returns the device master HLS playlist URL for an adamId.</summary>
    public async Task<string> MasterPlaylistUrlAsync(string adamId, CancellationToken cancellationToken = default)
        => (await DispatchAsync(adamId, cancellationToken)).MasterUrl;

    /// <summary>
    /// Builds a fresh SPC v2, posts it to /music/fps, and unwraps the CKC
    /// into a FairPlay content key.
    /// </summary>
    public async Task<AppleFairPlayKeyMaterial> FetchKeyAsync(
        string adamId, string keyUri, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(keyUri))
        {
            throw new ArgumentException("amcore: empty keyURI", nameof(keyUri));
        }

        var certDer = await FpsCertificateAsync(cancellationToken);
        ulong numericAdam = 0;
        if (!string.IsNullOrEmpty(adamId))
        {
            ulong.TryParse(adamId.Trim(), out numericAdam);
        }

        var artifact = AppleFairPlaySpc.BuildSpc(new AppleFairPlaySpcRequest
        {
            CertDer = certDer,
            KeyUri = keyUri,
            AdamId = numericAdam,
        });
        var payload = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, string>
        {
            ["guid"] = EffectiveGuid(),
            ["offline"] = "true",
            ["adamId"] = adamId.Trim(),
            ["spc"] = Convert.ToBase64String(artifact.Data),
            ["keyUri"] = keyUri,
        });
        var (status, _, respBody) = await DoStoreRequestAsync(
            "POST", FpsUrl,
            new Dictionary<string, string> { ["Content-Type"] = "application/json" },
            payload, new AppleStoreRequestOptions(), cancellationToken);
        if (status != 200)
        {
            if (AppleAccountSessionStatus.ClassifySessionFailure(status, null) is { } failure)
            {
                throw new AppleSessionExpiredException($"account: store session expired: /music/fps {failure.Reason}");
            }

            throw new InvalidOperationException($"amcore: /music/fps HTTP {status}");
        }

        using var doc = JsonDocument.Parse(respBody);
        Dictionary<string, object?>? rawDoc = null;
        try
        {
            rawDoc = AppleAccountDeviceProfile.JsonToDictionary(doc.RootElement);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            rawDoc = null;
        }

        int? replyStatus = doc.RootElement.TryGetProperty("status", out var statusElement)
            && statusElement.ValueKind == JsonValueKind.Number
            && statusElement.TryGetInt32(out var statusValue)
                ? statusValue
                : null;
        var errorCode = doc.RootElement.TryGetProperty("errorCode", out var errorElement)
            ? errorElement.ToString()
            : string.Empty;
        if (replyStatus is not null && replyStatus != 0)
        {
            if (rawDoc is not null && AppleAccountSessionStatus.IsDeviceLimitDoc(rawDoc))
            {
                throw new AppleDeviceLimitReachedException(
                    $"account: device slot limit reached (3058): /music/fps (status={replyStatus} errorCode={errorCode})");
            }

            if (rawDoc is not null && AppleAccountSessionStatus.ClassifySessionFailure(status, rawDoc) is { } failure)
            {
                throw new AppleSessionExpiredException($"account: store session expired: /music/fps {failure.Reason}");
            }

            var message = $"amcore: /music/fps rejected SPC (status={replyStatus} errorCode={errorCode})";
            if (replyStatus == -1002 || IsRegionalRefusalDoc(rawDoc))
            {
                throw new AppleRegionalUnavailableException(message);
            }

            throw new InvalidOperationException(message);
        }

        var ckcEncoded = doc.RootElement.TryGetProperty("ckc", out var ckcElement) && ckcElement.ValueKind == JsonValueKind.String
            ? ckcElement.GetString() ?? string.Empty
            : string.Empty;
        if (ckcEncoded.Length == 0)
        {
            throw new InvalidOperationException("amcore: /music/fps reply missing ckc");
        }

        var ckcBytes = Convert.FromBase64String(ckcEncoded);
        var ckcMessage = AppleFairPlayCkc.ParseCkc(ckcBytes);
        var unwrapped = AppleFairPlayCkc.UnwrapCkc(
            ckcMessage,
            artifact.Materials.R1,
            artifact.Materials.AntiReplaySeed,
            artifact.Materials.Sk);
        var fairPlayKey = new AppleFairPlayKey(unwrapped.Key, unwrapped.Iv);
        return new AppleFairPlayKeyMaterial(fairPlayKey, keyUri, ckcBytes);
    }

    /// <summary>
    /// Returns a cached or freshly exchanged Android API developer JWT.
    /// </summary>
    public async Task<string> DeveloperTokenAsync(CancellationToken cancellationToken = default)
    {
        string cached;
        double cachedExp;
        lock (_tokenLock)
        {
            cached = _apiToken;
            cachedExp = _apiTokenExp;
        }

        if (AppleAccountStoreClient.IsApiTokenFresh(
                cached, cachedExp, DateTimeOffset.UtcNow, AppleAccountStoreClient.DefaultTokenExpirySkew))
        {
            return cached;
        }

        try
        {
            await _store.EnsureSapAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Fall through to exchange attempt below.
        }

        var token = await _store.ExchangeApiTokenAsync(_session, AppleAccountStoreClient.DefaultClientId, 1, cancellationToken);
        if (token.Length > 0)
        {
            AppleAccountStoreClient.TryParseJwtExp(token, out var exp);
            lock (_tokenLock)
            {
                _apiToken = token;
                _apiTokenExp = exp;
            }

            return token;
        }

        throw new InvalidOperationException("auth: apiToken returned no token");
    }

    /// <summary>
    /// Returns a cached or freshly minted media-user-token, deduplicating
    /// concurrent mint requests and persisting fresh tokens to session.json.
    /// </summary>
    public async Task<AppleMediaUserToken> MediaUserTokenAsync(
        bool forceRefresh = false, CancellationToken cancellationToken = default)
    {
        Task<AppleMediaUserToken> flight;
        lock (_tokenLock)
        {
            if (!forceRefresh
                && _mediaToken.Length > 0
                && (_tokExpires == DateTimeOffset.MinValue || DateTimeOffset.UtcNow < _tokExpires))
            {
                var expires = _tokExpires == DateTimeOffset.MinValue
                    ? DateTimeOffset.UtcNow.Add(MediaTokenTtl)
                    : _tokExpires;
                return new AppleMediaUserToken(_mediaToken, _tokFetched, expires);
            }

            if (_tokenFlight is not null)
            {
                flight = _tokenFlight;
            }
            else
            {
                flight = RefreshMediaTokenWithCacheAsync();
                _tokenFlight = flight;
            }
        }

        return await flight.WaitAsync(cancellationToken);
    }

    private async Task<AppleMediaUserToken> RefreshMediaTokenWithCacheAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var tokens = await _store.AcquireAmpTokensAsync(_session, timeout.Token);
            var now = tokens.AcquiredAt > 0
                ? DateTimeOffset.FromUnixTimeMilliseconds((long)(tokens.AcquiredAt * 1000))
                : DateTimeOffset.UtcNow;
            var expires = now.Add(MediaTokenTtl);
            lock (_tokenLock)
            {
                _mediaToken = tokens.MediaUserToken;
                _apiToken = tokens.ApiToken;
                _apiTokenExp = tokens.ApiTokenExpiresAt;
                _tokFetched = now;
                _tokExpires = expires;
                _session.MediaUserToken = tokens.MediaUserToken;
                _session.ApiToken = tokens.ApiToken;
                _session.ApiTokenExpiresAt = tokens.ApiTokenExpiresAt;
                _session.MediaUserTokenAcquiredAt = tokens.AcquiredAt;
                _tokenFlight = null;
            }

            if (!string.IsNullOrEmpty(_sessionPath))
            {
                try
                {
                    AppleAccountStoreSession.UpdateSessionAmpTokens(_sessionPath, tokens);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Persistence is best-effort.
                }
            }

            return new AppleMediaUserToken(tokens.MediaUserToken, now, expires);
        }
        catch
        {
            lock (_tokenLock)
            {
                _tokenFlight = null;
            }

            throw;
        }
    }

    /// <summary>Checks the account's Apple Music subscription status.</summary>
    public Task<AppleSubscriptionStatus> SubscriptionStatusAsync(CancellationToken cancellationToken = default)
        => _store.SubscriptionStatusAsync(_session, cancellationToken);

    /// <summary>Lists all remote device slots bound to this Apple ID (max 10).</summary>
    public Task<AppleDeviceSlotList> ListDeviceSlotsAsync(CancellationToken cancellationToken = default)
        => _store.ListDeviceSlotsAsync(_session, cancellationToken);

    /// <summary>Unbinds a remote device slot by GUID.</summary>
    public Task RemoveDeviceSlotAsync(string guid, CancellationToken cancellationToken = default)
        => _store.RemoveDeviceSlotAsync(_session, guid, cancellationToken);

    /// <summary>Returns User-Agent/Cookie headers used when fetching CDN playlists/segments.</summary>
    public Dictionary<string, string> CdnHeaders()
    {
        var headers = new Dictionary<string, string>
        {
            ["User-Agent"] = _session.UserAgent.Length > 0
                ? _session.UserAgent
                : AppleAccountDeviceProfile.DefaultAgent,
        };
        var cookie = _session.Cookies.CdnHeader();
        if (cookie.Length > 0)
        {
            headers["Cookie"] = cookie;
        }

        return headers;
    }
}
