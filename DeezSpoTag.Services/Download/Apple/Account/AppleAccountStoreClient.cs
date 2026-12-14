// Ported from amcore-hiro-go v1.2.0 account/store.go.
// SyngUp/amcore-hiro-go commit b7345e4325ddd281b621d4f9f2cde5058dc361b0.
// Modified 2026-12-12: translated from Go to C#. Upstream is licensed under
// the GNU AGPL v3; see LICENSE.amcore-hiro-go.txt in the sibling FairPlay
// directory.

using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeezSpoTag.Services.Download.Apple.FairPlay;

namespace DeezSpoTag.Services.Download.Apple.Account;

/// <summary>One persisted HTTP cookie in a StoreSession.</summary>
public sealed class AppleAccountCookie
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("value")]
    public string Value { get; set; } = string.Empty;

    [JsonPropertyName("domain")]
    public string Domain { get; set; } = string.Empty;

    [JsonPropertyName("path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("expires")]
    public double? Expires { get; set; }

    internal bool Matches(string host, string path, double nowUnixSeconds)
    {
        if (Expires is { } expires && expires <= nowUnixSeconds)
        {
            return false;
        }

        var domain = Domain.TrimStart('.').ToLowerInvariant();
        var candidate = host.ToLowerInvariant();
        if (candidate != domain && !candidate.EndsWith("." + domain, StringComparison.Ordinal))
        {
            return false;
        }

        var cookiePath = Path.Length == 0 ? "/" : Path;
        return path.StartsWith(cookiePath, StringComparison.Ordinal);
    }
}

/// <summary>Cookie storage across StoreClient requests.</summary>
public sealed class AppleAccountCookieJar
{
    private readonly object _lock = new();
    private readonly List<AppleAccountCookie> _cookies = [];

    public AppleAccountCookieJar() { }
    internal AppleAccountCookieJar(IEnumerable<AppleAccountCookie> cookies) => _cookies.AddRange(cookies);

    /// <summary>Ingests Set-Cookie headers from an HTTP response.</summary>
    public void UpdateFromHeaders(string rawUrl, HttpResponseHeaders? headers)
    {
        if (headers is null || !Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri))
        {
            return;
        }

        if (!headers.TryGetValues("Set-Cookie", out var setCookies))
        {
            return;
        }

        var host = uri.Host;
        var path = string.IsNullOrEmpty(uri.AbsolutePath) ? "/" : uri.AbsolutePath;
        lock (_lock)
        {
            foreach (var setCookie in setCookies)
            {
                var parts = setCookie.Split(';');
                if (parts.Length == 0)
                {
                    continue;
                }

                var first = parts[0].Trim();
                var eq = first.IndexOf('=');
                if (eq < 0 || first[..eq].Trim().Length == 0)
                {
                    continue;
                }

                var cookie = new AppleAccountCookie
                {
                    Name = first[..eq].Trim(),
                    Value = first[(eq + 1)..].Trim(),
                    Domain = host,
                    Path = path,
                };
                foreach (var attribute in parts.Skip(1))
                {
                    var trimmed = attribute.Trim();
                    var lower = trimmed.ToLowerInvariant();
                    if (lower.StartsWith("domain=", StringComparison.Ordinal))
                    {
                        cookie.Domain = trimmed[7..].Trim();
                    }
                    else if (lower.StartsWith("path=", StringComparison.Ordinal))
                    {
                        cookie.Path = trimmed[5..].Trim();
                    }
                    else if (lower.StartsWith("expires=", StringComparison.Ordinal))
                    {
                        if (ParseCookieTime(trimmed[8..].Trim()) is { } expires)
                        {
                            cookie.Expires = expires;
                        }
                    }
                    else if (lower.StartsWith("max-age=", StringComparison.Ordinal))
                    {
                        if (int.TryParse(trimmed[8..].Trim(), out var seconds))
                        {
                            cookie.Expires = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + seconds;
                        }
                    }
                }

                _cookies.RemoveAll(existing => existing.Name == cookie.Name && existing.Domain == cookie.Domain);
                _cookies.Add(cookie);
            }
        }
    }

    /// <summary>Formats the Cookie header for a URL.</summary>
    public string HeaderFor(string rawUrl)
    {
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri))
        {
            return string.Empty;
        }

        var path = string.IsNullOrEmpty(uri.AbsolutePath) ? "/" : uri.AbsolutePath;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        List<AppleAccountCookie> matched;
        lock (_lock)
        {
            matched = _cookies.Where(c => c.Matches(uri.Host, path, now)).ToList();
        }

        var ordered = matched.OrderByDescending(c => c.Path.Length);
        return string.Join("; ", ordered.Select(c => $"{c.Name}={c.Value}"));
    }

    /// <summary>Merges cookies returned inside a Store login response body.</summary>
    public void MergeBodyCookies(string rawUrl, object? bodyCookies)
    {
        if (bodyCookies is not Dictionary<string, object?> dict || dict.Count == 0)
        {
            return;
        }

        var fallbackHost = Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) ? uri.Host : string.Empty;
        lock (_lock)
        {
            foreach (var (name, rawEntry) in dict)
            {
                if (name.Length == 0 || rawEntry is not Dictionary<string, object?> data)
                {
                    continue;
                }

                if (!data.TryGetValue("value", out var valueObj) || valueObj is not string value || value.Length == 0)
                {
                    continue;
                }

                var domain = AppleAccountStoreClient.StringField(data, "domain").Trim();
                if (domain.Length == 0)
                {
                    domain = fallbackHost;
                }

                var cookiePath = AppleAccountStoreClient.StringField(data, "path").Trim();
                if (cookiePath.Length == 0)
                {
                    cookiePath = "/";
                }

                var expires = ParseCookieTime(data.GetValueOrDefault("expires"));
                _cookies.RemoveAll(existing => existing.Name == name && existing.Domain == domain);
                _cookies.Add(new AppleAccountCookie
                {
                    Name = name,
                    Value = value,
                    Domain = domain,
                    Path = cookiePath,
                    Expires = expires,
                });
            }
        }
    }

    internal static double? ParseCookieTime(object? raw)
    {
        switch (raw)
        {
            case null:
                return null;
            case DateTimeOffset moment:
                return moment == default ? null : moment.ToUnixTimeSeconds();
            case double real:
                return real;
            case long integer:
                return integer;
            case int integer:
                return integer;
            case string text:
                {
                    var trimmed = text.Trim();
                    if (trimmed.Length == 0)
                    {
                        return null;
                    }

                    string[] formats =
                    [
                        "ddd, dd MMM yyyy HH:mm:ss 'GMT'",
                        "dddd, dd-MMM-yy HH:mm:ss 'GMT'",
                        "ddd MMM d HH:mm:ss yyyy",
                        "ddd, dd MMM yyyy HH:mm:ss zzz",
                        "yyyy-MM-ddTHH:mm:sszzz",
                        "yyyy-MM-ddTHH:mm:ss",
                    ];
                    foreach (var format in formats)
                    {
                        if (DateTimeOffset.TryParseExact(trimmed, format, CultureInfo.InvariantCulture,
                                DateTimeStyles.AssumeUniversal, out var parsed))
                        {
                            return parsed.ToUnixTimeSeconds();
                        }
                    }

                    return DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal, out var fallback)
                        ? fallback.ToUnixTimeSeconds()
                        : null;
                }
            default:
                return null;
        }
    }

    /// <summary>Returns a snapshot copy of all stored cookies.</summary>
    public List<AppleAccountCookie> All()
    {
        lock (_lock)
        {
            return _cookies.Select(c => new AppleAccountCookie
            {
                Name = c.Name,
                Value = c.Value,
                Domain = c.Domain,
                Path = c.Path,
                Expires = c.Expires,
            }).ToList();
        }
    }

    /// <summary>Returns all cookies joined as name=value for CDN requests.</summary>
    public string CdnHeader()
        => string.Join("; ", All().Select(c => $"{c.Name}={c.Value}"));
}

/// <summary>Authenticated Apple Store session credentials.</summary>
public sealed class AppleAccountStoreSession
{
    public string Guid { get; set; } = string.Empty;
    public string UserAgent { get; set; } = string.Empty;
    public string MachineId { get; set; } = string.Empty;
    public string Storefront { get; set; } = string.Empty;
    public string Dsid { get; set; } = string.Empty;
    public string PasswordToken { get; set; } = string.Empty;
    public AppleAccountCookieJar Cookies { get; set; } = new();
    public Dictionary<string, object?> Account { get; set; } = [];
    public string MediaUserToken { get; set; } = string.Empty;
    public string ApiToken { get; set; } = string.Empty;
    public double ApiTokenExpiresAt { get; set; }
    public double MediaUserTokenAcquiredAt { get; set; }

    /// <summary>Loads a flat session.json or nested store.json from disk.</summary>
    public static AppleAccountStoreSession LoadStoreSession(string path)
        => UnmarshalStoreSession(File.ReadAllBytes(path));

    /// <summary>Parses flat session.json or nested store.json.</summary>
    public static AppleAccountStoreSession UnmarshalStoreSession(byte[] raw)
    {
        using var doc = JsonDocument.Parse(raw);
        var map = AppleAccountDeviceProfile.JsonToDictionary(doc.RootElement);
        var session = new AppleAccountStoreSession();
        if (map.TryGetValue("account", out var accountValue) && accountValue is Dictionary<string, object?> account)
        {
            session.Account = account;
        }

        if (map.TryGetValue("subscriptionStatus", out var subValue) && !session.Account.ContainsKey("subscriptionStatus"))
        {
            session.Account["subscriptionStatus"] = subValue;
        }

        if (map.TryGetValue("accountFlags", out var flagsValue) && !session.Account.ContainsKey("accountFlags"))
        {
            session.Account["accountFlags"] = flagsValue;
        }

        session.Guid = AppleAccountStoreClient.StringField(map, "guid");
        session.UserAgent = AppleFairPlayIdentity.NormalizeAndroidUserAgent(
            FirstNonEmpty(
                AppleAccountStoreClient.StringField(map, "user_agent"),
                AppleAccountStoreClient.StringField(map, "userAgent"),
                AppleAccountDeviceProfile.DefaultAgent));
        session.MachineId = FirstNonEmpty(
            AppleAccountStoreClient.StringField(map, "machine_id"),
            AppleAccountStoreClient.StringField(map, "machineId"));
        session.Storefront = FirstNonEmpty(AppleAccountStoreClient.StringField(map, "storefront"), "143441");
        session.Dsid = FirstNonEmpty(
            AppleAccountStoreClient.StringField(map, "dsid"),
            AppleAccountStoreClient.StringField(session.Account, "dsPersonId"));
        session.PasswordToken = FirstNonEmpty(
            AppleAccountStoreClient.StringField(map, "passwordToken"),
            AppleAccountStoreClient.StringField(map, "password_token"),
            AppleAccountStoreClient.StringField(session.Account, "passwordToken"));
        session.Cookies = new AppleAccountCookieJar(ParseCookiesAny(map.GetValueOrDefault("cookies")));
        session.MediaUserToken = FirstNonEmpty(
            AppleAccountStoreClient.StringField(map, "mediaUserToken"),
            AppleAccountStoreClient.StringField(map, "media_user_token")).Trim();
        session.ApiToken = FirstNonEmpty(
            AppleAccountStoreClient.StringField(map, "apiToken"),
            AppleAccountStoreClient.StringField(map, "api_token")).Trim();
        session.ApiTokenExpiresAt = AppleAccountStoreClient.PositiveFloatField(map, "apiTokenExpiresAt", "api_token_expires_at");
        session.MediaUserTokenAcquiredAt = AppleAccountStoreClient.PositiveFloatField(
            map, "mediaUserTokenAcquiredAt", "media_user_token_acquired_at");
        if (session.Dsid.Length == 0 || session.PasswordToken.Length == 0)
        {
            throw new InvalidOperationException("auth: store session missing dsid or passwordToken");
        }

        return session;
    }

    private static string FirstNonEmpty(params string[] values)
    {
        foreach (var value in values)
        {
            if (value.Length > 0)
            {
                return value;
            }
        }

        return string.Empty;
    }

    private static List<AppleAccountCookie> ParseCookiesAny(object? raw)
    {
        var output = new List<AppleAccountCookie>();
        switch (raw)
        {
            case null:
                return output;
            case Dictionary<string, object?> map when map.TryGetValue("list", out var listValue):
                return ParseCookiesAny(listValue);
            case Dictionary<string, object?> map:
                foreach (var (name, value) in map)
                {
                    if (name.Length > 0)
                    {
                        output.Add(new AppleAccountCookie
                        {
                            Name = name,
                            Value = value?.ToString() ?? string.Empty,
                            Domain = ".apple.com",
                            Path = "/",
                        });
                    }
                }

                return output;
            case List<object?> list:
                foreach (var item in list)
                {
                    if (item is not Dictionary<string, object?> entry)
                    {
                        continue;
                    }

                    var name = AppleAccountStoreClient.StringField(entry, "name");
                    if (name.Length == 0)
                    {
                        continue;
                    }

                    var cookie = new AppleAccountCookie
                    {
                        Name = name,
                        Value = AppleAccountStoreClient.StringField(entry, "value"),
                        Domain = FirstNonEmpty(AppleAccountStoreClient.StringField(entry, "domain"), ".apple.com"),
                        Path = FirstNonEmpty(AppleAccountStoreClient.StringField(entry, "path"), "/"),
                    };
                    if (entry.TryGetValue("expires", out var expiresValue) && expiresValue is double expires)
                    {
                        cookie.Expires = expires;
                    }

                    output.Add(cookie);
                }

                return output;
            default:
                return output;
        }
    }

    /// <summary>Writes a flat Hiro-compatible session.json file atomically.</summary>
    public void SaveRunSession(string path)
    {
        var payload = new Dictionary<string, object?>
        {
            ["dsid"] = Dsid,
            ["passwordToken"] = PasswordToken,
            ["storefront"] = Storefront.Length > 0 ? Storefront : "143441",
            ["cookies"] = Cookies.All(),
            ["userAgent"] = UserAgent.Length > 0 ? UserAgent : AppleAccountDeviceProfile.DefaultAgent,
        };
        if (Guid.Length > 0)
        {
            payload["guid"] = Guid;
        }

        if (MachineId.Length > 0)
        {
            payload["machine_id"] = MachineId;
        }

        if (Account.Count > 0)
        {
            if (AppleAccountSessionStatus.SanitizeSubscriptionStatus(Account.GetValueOrDefault("subscriptionStatus")) is { } sub)
            {
                payload["subscriptionStatus"] = sub;
            }

            if (AppleAccountSessionStatus.SanitizeAccountFlags(Account.GetValueOrDefault("accountFlags")) is { } flags)
            {
                payload["accountFlags"] = flags;
            }
        }

        if (MediaUserToken.Trim().Length > 0)
        {
            payload["mediaUserToken"] = MediaUserToken.Trim();
        }

        if (ApiToken.Trim().Length > 0)
        {
            payload["apiToken"] = ApiToken.Trim();
        }

        if (ApiTokenExpiresAt > 0)
        {
            payload["apiTokenExpiresAt"] = ApiTokenExpiresAt;
        }

        if (MediaUserTokenAcquiredAt > 0)
        {
            payload["mediaUserTokenAcquiredAt"] = MediaUserTokenAcquiredAt;
        }

        var raw = JsonSerializer.SerializeToUtf8Bytes(payload, new JsonSerializerOptions { WriteIndented = true });
        AppleAccountDeviceProfile.WriteFileAtomic(path, raw, 384);
    }

    /// <summary>
    /// Atomically caches AMP token fields into an existing session JSON file
    /// while preserving all other fields. No-op if the file does not exist.
    /// </summary>
    public static void UpdateSessionAmpTokens(string path, AppleAmpTokens tokens)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            return;
        }

        using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
        var map = AppleAccountDeviceProfile.JsonToDictionary(doc.RootElement);
        if (tokens.MediaUserToken.Trim().Length > 0)
        {
            map["mediaUserToken"] = tokens.MediaUserToken.Trim();
        }

        if (tokens.ApiToken.Trim().Length > 0)
        {
            map["apiToken"] = tokens.ApiToken.Trim();
        }

        if (tokens.ApiTokenExpiresAt > 0)
        {
            map["apiTokenExpiresAt"] = tokens.ApiTokenExpiresAt;
        }

        if (tokens.AcquiredAt > 0)
        {
            map["mediaUserTokenAcquiredAt"] = tokens.AcquiredAt;
        }

        var raw = JsonSerializer.SerializeToUtf8Bytes(map, new JsonSerializerOptions { WriteIndented = true });
        AppleAccountDeviceProfile.WriteFileAtomic(path, raw, 384);
    }
}

/// <summary>Handles an AMD-Action::SP provisioning challenge during login.</summary>
public delegate Task<AppleAccountDeviceProfile> AppleLoginProvisionerAsync(
    byte[] spim, Dictionary<string, object?> result, HttpResponseHeaders headers, CancellationToken cancellationToken);

/// <summary>Customizes SAP action-signature behavior for store requests.</summary>
public sealed class AppleStoreRequestOptions
{
    public byte[]? SignData { get; init; }
    public bool HasSignData { get; init; }
    public bool NoSign { get; init; }
}

/// <summary>
/// Performs authenticated Apple Store requests using a provisioned device
/// profile (or a first-boot identity prior to SP provisioning) and optional SAP.
/// </summary>
public sealed partial class AppleAccountStoreClient
{
    public const string AmdDataHeader = "X-Apple-AMD-Data";
    public const string AmdActionHeader = "X-Apple-AMD-Action";

    private readonly HttpClient _http;
    private readonly HttpClient _noRedirect;
    private readonly object _lock = new();
    private readonly string _bagUrl = AppleAccountDeviceProfile.StoreBagUrl;
    private AppleAccountDeviceProfile? _profile;
    private string _guid;
    private string _userAgent;
    private AppleLoginProvisionerAsync? _provisioner;
    private Dictionary<string, object?>? _bag;
    private Task<Dictionary<string, object?>>? _bagFlight;
    private string _storefront;
    private AppleSapSession? _sap;
    private Task<AppleSapSession>? _sapFlight;
    private TimeSpan _clockOffset;
    private Func<DateTimeOffset>? _nowFn;

    public AppleAccountStoreClient(HttpClient httpClient, AppleAccountDeviceProfile profile, HttpClient? noRedirectClient = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.State.Profile != AppleAccountStateBody.ProfileStore)
        {
            throw new ArgumentException("auth: StoreClient requires a store device profile", nameof(profile));
        }

        _http = httpClient ?? new HttpClient(new HttpClientHandler()) { Timeout = TimeSpan.FromSeconds(30) };
        _noRedirect = noRedirectClient ?? CreateNoRedirectClient();
        _profile = profile;
        _guid = profile.Guid;
        _userAgent = profile.GetUserAgent();
        _storefront = string.IsNullOrEmpty(profile.Storefront) ? "143441" : profile.Storefront;
    }

    private AppleAccountStoreClient(
        HttpClient httpClient, HttpClient? noRedirectClient, string guid, string userAgent, string storefront)
    {
        _http = httpClient;
        _noRedirect = noRedirectClient ?? CreateNoRedirectClient();
        _guid = guid;
        _userAgent = userAgent;
        _storefront = storefront;
    }

    private static HttpClient CreateNoRedirectClient()
        => new(new HttpClientHandler { AllowAutoRedirect = false }, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(30),
        };

    /// <summary>Creates a first-boot client with no provisioned profile yet.</summary>
    public static AppleAccountStoreClient CreateFirstBoot(
        HttpClient httpClient, AppleFairPlayDeviceIdentity identity, string? storefront,
        HttpClient? noRedirectClient = null)
    {
        if (string.IsNullOrWhiteSpace(identity.Guid) && string.IsNullOrWhiteSpace(identity.AndroidId))
        {
            throw new ArgumentException("auth: first-boot StoreClient requires a device identity", nameof(identity));
        }

        var userAgent = string.IsNullOrEmpty(identity.AndroidId)
            ? AppleAccountDeviceProfile.DefaultAgent
            : AppleFairPlayIdentity.AndroidUserAgent(identity.AndroidId);
        return new AppleAccountStoreClient(
            httpClient,
            noRedirectClient,
            identity.Guid,
            userAgent,
            string.IsNullOrEmpty(storefront) ? "143441" : storefront);
    }

    /// <summary>Returns the underlying device profile (null before first-boot provisioning).</summary>
    public AppleAccountDeviceProfile? Profile()
    {
        lock (_lock)
        {
            return _profile;
        }
    }

    /// <summary>Returns the active User-Agent sent by this client.</summary>
    public string UserAgent()
    {
        lock (_lock)
        {
            return _userAgent;
        }
    }

    /// <summary>Installs a callback invoked on AMD-Action::SP login challenges.</summary>
    public void SetProvisioner(AppleLoginProvisionerAsync? provisioner)
    {
        lock (_lock)
        {
            _provisioner = provisioner;
        }
    }

    /// <summary>Rebinds AMD proofs, GUID, and User-Agent from a fresh profile.</summary>
    public void AdoptProfile(AppleAccountDeviceProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.State.Profile != AppleAccountStateBody.ProfileStore)
        {
            throw new ArgumentException("auth: StoreClient requires a store device profile", nameof(profile));
        }

        lock (_lock)
        {
            _profile = profile;
            if (profile.Guid.Length > 0)
            {
                _guid = profile.Guid;
            }

            var userAgent = profile.GetUserAgent();
            if (userAgent.Length > 0)
            {
                _userAgent = userAgent;
            }
        }
    }

    /// <summary>Attaches a pre-established SAP session.</summary>
    public void SetSap(AppleSapSession? sap)
    {
        lock (_lock)
        {
            _sap = sap;
        }
    }

    internal void SetNowFnForTests(Func<DateTimeOffset>? nowFn)
    {
        lock (_lock)
        {
            _nowFn = nowFn;
        }
    }

    private DateTimeOffset LocalNow()
    {
        lock (_lock)
        {
            return _nowFn?.Invoke() ?? DateTimeOffset.UtcNow;
        }
    }

    /// <summary>Current time adjusted by the latest authoritative server clock offset.</summary>
    public DateTimeOffset ServerNow()
    {
        TimeSpan offset;
        Func<DateTimeOffset>? nowFn;
        lock (_lock)
        {
            offset = _clockOffset;
            nowFn = _nowFn;
        }

        return (nowFn?.Invoke() ?? DateTimeOffset.UtcNow).Add(offset);
    }

    /// <summary>Returns the currently tracked authoritative server clock offset.</summary>
    public TimeSpan ClockOffset()
    {
        lock (_lock)
        {
            return _clockOffset;
        }
    }

    /// <summary>
    /// Updates the OTP clock offset from a Date header only for authoritative
    /// non-cached Apple store/auth responses. Returns true when updated.
    /// </summary>
    public bool SyncClockFromResponse(string rawUrl, HttpResponseHeaders? headers)
    {
        if (!AppleAccountClock.IsClockAuthoritativeResponse(rawUrl, headers) || headers is null)
        {
            return false;
        }

        if (!headers.TryGetValues("Date", out var dateValues))
        {
            return false;
        }

        var dateValue = dateValues.FirstOrDefault()?.Trim() ?? string.Empty;
        if (dateValue.Length == 0 || !TryParseHttpDate(dateValue, out var serverTime))
        {
            return false;
        }

        var offset = serverTime - LocalNow();
        lock (_lock)
        {
            _clockOffset = offset;
        }

        return true;
    }

    private static bool TryParseHttpDate(string value, out DateTimeOffset result)
    {
        string[] formats =
        [
            "ddd, dd MMM yyyy HH:mm:ss 'GMT'",
            "dddd, dd-MMM-yy HH:mm:ss 'GMT'",
            "ddd MMM d HH:mm:ss yyyy",
            "ddd, dd MMM yyyy HH:mm:ss zzz",
        ];
        foreach (var format in formats)
        {
            if (DateTimeOffset.TryParseExact(value, format, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out result))
            {
                return true;
            }
        }

        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out result);
    }

    /// <summary>Fetches and caches the Store URL bag, deduplicating concurrent cold starts.</summary>
    public async Task<Dictionary<string, object?>> LoadBagAsync(CancellationToken cancellationToken = default)
    {
        Task<Dictionary<string, object?>> flight;
        lock (_lock)
        {
            if (_bag is not null)
            {
                return _bag;
            }

            if (_bagFlight is not null)
            {
                flight = _bagFlight;
            }
            else
            {
                flight = FetchBagWithCacheAsync();
                _bagFlight = flight;
            }
        }

        return await flight.WaitAsync(cancellationToken);
    }

    private async Task<Dictionary<string, object?>> FetchBagWithCacheAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var doc = await FetchBagAsync(timeout.Token);
            lock (_lock)
            {
                _bag = doc;
                var storefront = StorefrontFromBag(doc);
                if (storefront.Length > 0)
                {
                    _storefront = storefront;
                }

                if (_bagFlight is not null)
                {
                    _bagFlight = null;
                }
            }

            return doc;
        }
        catch
        {
            lock (_lock)
            {
                _bagFlight = null;
            }

            throw;
        }
    }

    /// <summary>Returns the bag endpoint augmented with format/locale parameters.</summary>
    public string BagRequestUrl()
    {
        if (_bagUrl.Contains("format=json", StringComparison.Ordinal))
        {
            return _bagUrl;
        }

        string storefront;
        lock (_lock)
        {
            storefront = _profile is { Storefront.Length: > 0 } ? _profile.Storefront : _storefront;
        }

        var (locale, _) = AppleAccountStorefront.StorefrontRegion(storefront);
        var separator = _bagUrl.Contains('?') ? "&" : "?";
        return _bagUrl + separator + "format=json&locale=" + locale.Replace('_', '-');
    }

    private async Task<Dictionary<string, object?>> FetchBagAsync(CancellationToken cancellationToken)
    {
        var bagUrl = BagRequestUrl();
        var (status, headers, body) = await AppleAccountDeviceProfile.DoHttpAsync(
            _http, "GET", bagUrl, new Dictionary<string, string> { ["User-Agent"] = UserAgent() }, null,
            cancellationToken);
        SyncClockFromResponse(bagUrl, headers);
        if (status != 200)
        {
            throw new InvalidOperationException($"auth: load bag HTTP {status}");
        }

        var doc = AppleAccountDeviceProfile.DecodePlistOrJson(body);
        if (doc.TryGetValue("urlBag", out var urlBagValue) && urlBagValue is Dictionary<string, object?> urlBag)
        {
            return urlBag;
        }

        return doc;
    }

    private static string StorefrontFromBag(Dictionary<string, object?> bag)
    {
        var id = StringField(bag, "storeFrontId");
        return id.Length == 0 ? string.Empty : id + StringField(bag, "storefront-header-suffix");
    }

    /// <summary>
    /// Returns standard Store headers with fresh AMD OTP proofs (omitted on
    /// unprovisioned first-boot clients).
    /// </summary>
    public Dictionary<string, string> BaseHeaders()
    {
        string storefront;
        string userAgent;
        AppleAccountDeviceProfile? profile;
        lock (_lock)
        {
            storefront = _storefront;
            userAgent = _userAgent;
            profile = _profile;
        }

        var (locale, _) = AppleAccountStorefront.StorefrontRegion(storefront);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["User-Agent"] = userAgent,
            ["Content-Type"] = "application/x-apple-plist",
            ["Accept-Language"] = locale.Replace('_', '-'),
            ["X-Apple-Store-Front"] = storefront,
        };
        if (profile is not null)
        {
            var machineId = profile.MachineIDHeader();
            if (machineId.Length > 0)
            {
                headers["X-Apple-AMD-M"] = machineId;
            }

            var otp = profile.OtpHeader(ServerNow().ToUnixTimeSeconds());
            if (otp.Length > 0)
            {
                headers["X-Apple-AMD"] = otp;
            }
        }

        return headers;
    }

    /// <summary>Opens and caches a SAP session, deduplicating concurrent handshakes.</summary>
    public async Task<AppleSapSession> EnsureSapAsync(CancellationToken cancellationToken = default)
    {
        Task<AppleSapSession> flight;
        lock (_lock)
        {
            if (_sap is not null && _sap.Ready())
            {
                return _sap;
            }

            if (_sapFlight is not null)
            {
                flight = _sapFlight;
            }
            else
            {
                flight = OpenSapWithCacheAsync();
                _sapFlight = flight;
            }
        }

        return await flight.WaitAsync(cancellationToken);
    }

    private async Task<AppleSapSession> OpenSapWithCacheAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var sap = await OpenSapAsync(timeout.Token);
            lock (_lock)
            {
                _sap = sap;
                _sapFlight = null;
            }

            return sap;
        }
        catch
        {
            lock (_lock)
            {
                _sapFlight = null;
            }

            throw;
        }
    }

    private async Task<AppleSapSession> OpenSapAsync(CancellationToken cancellationToken)
    {
        var bag = await LoadBagAsync(cancellationToken);
        var headers = BaseHeaders();
        headers.Remove("X-Apple-AMD");
        headers.Remove("X-Apple-AMD-M");
        headers.Remove("X-Apple-Store-Front");
        return await OpenSapSessionAsync(_http, bag, headers, "android", cancellationToken);
    }

    internal static async Task<AppleSapSession> OpenSapSessionAsync(
        HttpClient httpClient, Dictionary<string, object?> bag,
        IReadOnlyDictionary<string, string> commonHeaders, string platform, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(platform))
        {
            platform = "android";
        }

        var contentType = string.Equals(platform, "macos", StringComparison.Ordinal)
            ? "application/x-plist"
            : "application/x-apple-plist";
        var certUrl = bag.TryGetValue("sign-sap-setup-cert", out var certValue) ? certValue as string ?? string.Empty : string.Empty;
        var setupUrl = bag.TryGetValue("sign-sap-setup", out var setupValue) ? setupValue as string ?? string.Empty : string.Empty;
        if (certUrl.Length == 0 || setupUrl.Length == 0)
        {
            throw new InvalidOperationException("auth: bag missing SAP setup endpoints");
        }

        if (string.Equals(platform, "android", StringComparison.Ordinal))
        {
            try
            {
                using var probeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var probeHeaders = new Dictionary<string, string>();
                if (commonHeaders.TryGetValue("User-Agent", out var probeAgent))
                {
                    probeHeaders["User-Agent"] = probeAgent;
                }

                await AppleAccountDeviceProfile.DoHttpAsync(
                    httpClient, "GET", "https://xp.apple.com/register", probeHeaders, null, probeTimeout.Token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // Best-effort registration probe.
            }
        }

        var (certStatus, _, certBody) = await AppleAccountDeviceProfile.DoHttpAsync(
            httpClient, "GET", certUrl, commonHeaders, null, cancellationToken);
        if (certStatus != 200)
        {
            throw new InvalidOperationException($"auth: SAP cert HTTP {certStatus}");
        }

        var certDoc = AppleAccountDeviceProfile.DecodePlistOrJson(certBody);
        var certRaw = AppleAccountDeviceProfile.ExtractBytesField(certDoc, "sign-sap-setup-cert");
        var session = new AppleSapSession(certRaw, null, 66);
        var setupBody = AppleFairPlayPlist.MarshalXml(new Dictionary<string, object?>
        {
            ["sign-sap-setup-buffer"] = session.Request(),
        });
        var headers = new Dictionary<string, string>(commonHeaders, StringComparer.OrdinalIgnoreCase)
        {
            ["Content-Type"] = contentType,
        };
        var (setupStatus, _, setupReplyBody) = await AppleAccountDeviceProfile.DoHttpAsync(
            httpClient, "POST", setupUrl, headers, setupBody, cancellationToken);
        if (setupStatus != 200)
        {
            throw new InvalidOperationException($"auth: SAP setup HTTP {setupStatus}");
        }

        var setupDoc = AppleAccountDeviceProfile.DecodePlistOrJson(setupReplyBody);
        var reply = AppleAccountDeviceProfile.ExtractBytesField(setupDoc, "sign-sap-setup-buffer");
        session.Finish(reply);
        return session;
    }

    /// <summary>
    /// Performs native direct password login. A non-empty twoFactorCode is
    /// submitted immediately as attempt 2; otherwise the two-factor callback
    /// (when supplied) is invoked on a -22947 challenge.
    /// </summary>
    public async Task<AppleAccountStoreSession> LoginAsync(
        string email, string password, string? twoFactorCode = null,
        Func<Task<string>>? twoFactorFn = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(email) || string.IsNullOrEmpty(password))
        {
            throw new ArgumentException("auth: email and password are required");
        }

        var bag = await LoadBagAsync(cancellationToken);
        var authUrl = bag.TryGetValue("authenticateAccount", out var authValue) && authValue is string authText
            ? authText
            : string.Empty;
        if (!authUrl.StartsWith("https://", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("auth: bag missing authenticateAccount URL");
        }

        var sap = await EnsureSapAsync(cancellationToken);

        string ResolveGuid()
        {
            AppleAccountDeviceProfile? profile;
            string guid;
            lock (_lock)
            {
                profile = _profile;
                guid = _guid;
            }

            if (profile is not null)
            {
                return profile.Guid.Length > 0 ? profile.Guid : profile.StoreID();
            }

            if (guid.Length > 0)
            {
                return guid;
            }

            throw new InvalidOperationException("auth: login requires a device GUID");
        }

        var jar = new AppleAccountCookieJar();
        var code = string.Empty;
        if (!string.IsNullOrWhiteSpace(twoFactorCode))
        {
            code = CleanTwoFactorCode(twoFactorCode);
        }

        var retried = false;
        var storefrontSwitched = false;
        var redirects = 0;
        bool provisioned;
        lock (_lock)
        {
            // A client already carrying a valid ADI must never bootstrap via SP.
            provisioned = _profile is not null && _profile.State.ProfileData.Length > 0;
        }

        while (true)
        {
            var guid = ResolveGuid();
            var attempt = code.Length > 0 || retried ? "2" : "1";
            var body = AppleFairPlayPlist.MarshalXml(new Dictionary<string, object?>
            {
                ["attempt"] = attempt,
                ["appleId"] = email,
                ["password"] = password + code,
                ["rmp"] = "0",
                ["createSession"] = "true",
                ["why"] = "signIn",
                ["guid"] = guid,
            });
            var headers = BaseHeaders();
            var cookieHeader = jar.HeaderFor(authUrl);
            if (cookieHeader.Length > 0)
            {
                headers["Cookie"] = cookieHeader;
            }

            headers["X-Apple-ActionSignature"] = sap.Base64Sign(body);
            var (status, respHeaders, respBody) = await AppleAccountDeviceProfile.DoHttpAsync(
                _noRedirect, "POST", authUrl, headers, body, cancellationToken);
            SyncClockFromResponse(authUrl, respHeaders);
            jar.UpdateFromHeaders(authUrl, respHeaders);

            if (status is 302 or 307)
            {
                var location = respHeaders.TryGetValues("Location", out var locations)
                    ? locations.FirstOrDefault()?.Trim() ?? string.Empty
                    : string.Empty;
                redirects++;
                if (location.Length == 0 || redirects > 3)
                {
                    throw new InvalidOperationException("auth: invalid store authentication redirect");
                }

                if (location.StartsWith("/", StringComparison.Ordinal)
                    && Uri.TryCreate(authUrl, UriKind.Absolute, out var authUri))
                {
                    location = $"{authUri.Scheme}://{authUri.Host}{location}";
                }

                authUrl = location;
                continue;
            }

            if (status != 200)
            {
                throw new InvalidOperationException($"auth: store authentication HTTP {status}");
            }

            var result = AppleAccountDeviceProfile.DecodePlistOrJson(respBody);
            AppleLoginProvisionerAsync? provisioner;
            lock (_lock)
            {
                provisioner = _provisioner;
            }

            if (!provisioned && provisioner is not null && IsSpChallenge(result, respHeaders))
            {
                var blob = respHeaders.TryGetValues(AmdDataHeader, out var blobs)
                    ? blobs.FirstOrDefault()?.Trim() ?? string.Empty
                    : string.Empty;
                if (blob.Length == 0)
                {
                    throw new InvalidOperationException("auth: AMD provisioning challenge carried no amd-data header");
                }

                var remainder = blob.Length % 4;
                if (remainder != 0)
                {
                    blob = blob.PadRight(blob.Length + (4 - remainder), '=');
                }

                byte[] spimBytes;
                try
                {
                    spimBytes = Convert.FromBase64String(blob);
                }
                catch (FormatException ex)
                {
                    throw new InvalidOperationException($"auth: decode AMD SPIM header: {ex.Message}", ex);
                }

                var newProfile = await provisioner(spimBytes, result, respHeaders, cancellationToken);
                AdoptProfile(newProfile);
                provisioned = true;
                continue;
            }

            var action = result.TryGetValue("action", out var actionValue)
                ? actionValue as Dictionary<string, object?> ?? []
                : new Dictionary<string, object?>();
            var actionKind = StringField(action, "kind");
            var mAllowed = result.TryGetValue("m-allowed", out var allowedValue) && allowedValue is bool allowed && allowed;
            var dsid = StringField(result, "dsPersonId");
            var passwordToken = StringField(result, "passwordToken");
            var accepted = mAllowed && (actionKind == "SetUserAndReset" || action.Count == 0);
            if (accepted && dsid.Length > 0 && passwordToken.Length > 0)
            {
                jar.MergeBodyCookies(authUrl, result.GetValueOrDefault("cookies"));
                string clientStorefront;
                string clientUserAgent;
                AppleAccountDeviceProfile? profileSnapshot;
                lock (_lock)
                {
                    clientStorefront = _storefront;
                    clientUserAgent = _userAgent;
                    profileSnapshot = _profile;
                }

                var storefront = FirstNonEmpty(
                    GetHeader(respHeaders, "X-Set-Apple-Store-Front"),
                    GetHeader(respHeaders, "X-Apple-Store-Front"),
                    clientStorefront);
                return new AppleAccountStoreSession
                {
                    Guid = guid,
                    UserAgent = clientUserAgent,
                    MachineId = profileSnapshot?.MachineIDHeader() ?? string.Empty,
                    Storefront = storefront,
                    Dsid = dsid,
                    PasswordToken = passwordToken,
                    Cookies = jar,
                    Account = result,
                };
            }

            var errorCode = StringField(result, "errorCode");
            var failureType = StringField(result, "failureType");
            var customerMessage = StringField(result, "customerMessage");
            var nextStorefront = GetHeader(respHeaders, "X-Set-Apple-Store-Front").Trim();
            if (!storefrontSwitched
                && actionKind == "SetUserAndReset"
                && failureType.Length == 0
                && errorCode.Length == 0
                && nextStorefront.Length > 0)
            {
                bool changed;
                lock (_lock)
                {
                    changed = nextStorefront != _storefront;
                    if (changed)
                    {
                        _storefront = nextStorefront;
                    }
                }

                if (changed)
                {
                    storefrontSwitched = true;
                    code = string.Empty;
                    continue;
                }
            }

            if (errorCode == "-22947"
                || (failureType.Length == 0 && customerMessage == "MZFinance.BadLogin.Configurator_message"))
            {
                if (code.Length > 0)
                {
                    var hint = AppleAccountSessionStatus.ServiceErrorHint("-22947");
                    throw new AppleTwoFactorCodeRejectedException(
                        hint.Length > 0
                            ? $"auth: store login verification code rejected (attempt=2, errorCode=-22947) — {hint}"
                            : "auth: store login verification code rejected (attempt=2, errorCode=-22947)");
                }

                if (twoFactorFn is null)
                {
                    throw new AppleTwoFactorRequiredException(
                        "auth: two-factor verification code required (-22947)");
                }

                var rawCode = await twoFactorFn();
                code = CleanTwoFactorCode(rawCode);
                continue;
            }

            if (failureType == "-5000" && !retried && code.Length == 0)
            {
                retried = true;
                continue;
            }

            throw new InvalidOperationException(FormatStoreRejection(result, "auth: store authentication rejected"));
        }
    }

    private static string GetHeader(HttpResponseHeaders headers, string name)
        => headers.TryGetValues(name, out var values) ? values.FirstOrDefault()?.Trim() ?? string.Empty : string.Empty;

    private static bool IsSpChallenge(Dictionary<string, object?> result, HttpResponseHeaders headers)
    {
        if (StringField(result, "customerMessage").StartsWith("AMD-Action::SP", StringComparison.Ordinal))
        {
            return true;
        }

        return string.Equals(GetHeader(headers, AmdActionHeader), "SP", StringComparison.OrdinalIgnoreCase);
    }

    public static string CleanTwoFactorCode(string raw)
    {
        var clean = new string(raw.Where(c => !char.IsWhiteSpace(c)).ToArray());
        if (clean.Length != 6 || clean.Any(c => c is < '0' or > '9'))
        {
            throw new ArgumentException("auth: verification code must be 6 digits", nameof(raw));
        }

        return clean;
    }

    private static string TruncateRunes(string value, int max)
        => value.Length <= max ? value : value[..max];

    internal static string FormatStoreRejection(Dictionary<string, object?> result, string prefix)
    {
        if (string.IsNullOrEmpty(prefix))
        {
            prefix = "auth: store authentication rejected";
        }

        var action = result.TryGetValue("action", out var actionValue)
            ? actionValue as Dictionary<string, object?> ?? []
            : new Dictionary<string, object?>();
        var failure = AppleAccountSessionStatus.CleanCode(result.GetValueOrDefault("failureType"));
        var errorCode = AppleAccountSessionStatus.CleanCode(result.GetValueOrDefault("errorCode"));
        var status = AppleAccountSessionStatus.CleanCode(result.GetValueOrDefault("status"));
        var customerMessage = StringField(result, "customerMessage").Trim();
        var actionKind = StringField(action, "kind").Trim();

        var parts = new List<string> { "failure " + (failure.Length > 0 ? failure : "unknown") };
        if (errorCode.Length > 0)
        {
            parts.Add("errorCode " + errorCode);
        }

        parts.Add("customer " + (customerMessage.Length > 0 ? customerMessage : "-"));
        parts.Add("action " + (actionKind.Length > 0 ? actionKind : "-"));
        if (result.TryGetValue("m-allowed", out var allowedValue) && allowedValue is bool allowed && !allowed)
        {
            parts.Add("m-allowed false");
        }
        else if (actionKind == "SetUserAndReset")
        {
            var missing = new List<string>();
            if (!(result.TryGetValue("m-allowed", out var mAllowedValue) && mAllowedValue is bool mAllowed && mAllowed))
            {
                missing.Add("m-allowed");
            }

            if (StringField(result, "dsPersonId").Length == 0)
            {
                missing.Add("dsPersonId");
            }

            if (StringField(result, "passwordToken").Length == 0)
            {
                missing.Add("passwordToken");
            }

            if (missing.Count > 0)
            {
                parts.Add("missing " + string.Join("/", missing));
            }
        }

        if (status.Length > 0 && status != "0")
        {
            parts.Add("status " + status);
        }

        switch (result.GetValueOrDefault("dialog"))
        {
            case Dictionary<string, object?> dialog:
                {
                    var kind = FirstNonEmpty(StringField(dialog, "kind"), StringField(dialog, "type")).Trim();
                    if (kind.Length > 0)
                    {
                        parts.Add("dialog " + kind);
                    }

                    foreach (var key in new[] { "message", "explanation", "title" })
                    {
                        if (dialog.TryGetValue(key, out var dialogValue) && dialogValue is string text
                            && !string.IsNullOrWhiteSpace(text))
                        {
                            parts.Add($"{key} \"{TruncateRunes(text.Trim(), 200)}\"");
                            break;
                        }
                    }

                    break;
                }
            case string text when !string.IsNullOrWhiteSpace(text):
                parts.Add($"dialog \"{TruncateRunes(text.Trim(), 200)}\"");
                break;
        }

        var message = $"{prefix} ({string.Join(", ", parts)})";
        var hint = AppleAccountSessionStatus.ServiceErrorHint(errorCode, failure, status, customerMessage);
        return hint.Length > 0 ? message + " — " + hint : message;
    }

    /// <summary>Performs an authenticated Store request with SAP signing.</summary>
    public Task<(int Status, HttpResponseHeaders Headers, byte[] Body)> RequestAsync(
        AppleAccountStoreSession session, string method, string rawUrl,
        IReadOnlyDictionary<string, string>? extraHeaders, byte[]? body,
        CancellationToken cancellationToken = default)
        => RequestWithOptionsAsync(
            session, method, rawUrl, extraHeaders, body, new AppleStoreRequestOptions(), cancellationToken);

    /// <summary>Performs an authenticated Store request with customizable SAP signing.</summary>
    public async Task<(int Status, HttpResponseHeaders Headers, byte[] Body)> RequestWithOptionsAsync(
        AppleAccountStoreSession session, string method, string rawUrl,
        IReadOnlyDictionary<string, string>? extraHeaders, byte[]? body,
        AppleStoreRequestOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (!rawUrl.Contains("://", StringComparison.Ordinal))
        {
            var bag = await LoadBagAsync(cancellationToken);
            var target = bag.TryGetValue(rawUrl, out var targetValue) ? targetValue as string ?? string.Empty : string.Empty;
            if (target.Length == 0)
            {
                throw new InvalidOperationException($"auth: unknown bag endpoint \"{rawUrl}\"");
            }

            rawUrl = target;
        }

        var headers = BaseHeaders();
        var hasExplicitContentType = extraHeaders?.Keys.Any(k => string.Equals(k, "content-type", StringComparison.OrdinalIgnoreCase)) ?? false;
        if (string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase) && !hasExplicitContentType)
        {
            headers.Remove("Content-Type");
        }

        if (extraHeaders is not null)
        {
            foreach (var (key, value) in extraHeaders)
            {
                var lower = key.ToLowerInvariant();
                if (lower is "x-token" or "x-dsid" or "cookie" or "x-apple-actionsignature" or "x-apple-amd" or "x-apple-amd-m")
                {
                    continue;
                }

                headers.Remove(key);
                headers[key] = value;
            }
        }

        headers["X-Dsid"] = session.Dsid;
        headers["X-Token"] = session.PasswordToken;
        if (session.Storefront.Length > 0)
        {
            headers["X-Apple-Store-Front"] = session.Storefront;
        }

        var cookieHeader = session.Cookies.HeaderFor(rawUrl);
        if (cookieHeader.Length > 0)
        {
            headers["Cookie"] = cookieHeader;
        }

        AppleSapSession? sap;
        lock (_lock)
        {
            sap = _sap;
        }

        if (!options.NoSign && sap is not null && sap.Ready())
        {
            var signInput = options.HasSignData ? options.SignData ?? [] : body ?? [];
            headers["X-Apple-ActionSignature"] = sap.Base64Sign(signInput);
        }

        var (status, respHeaders, respBody) = await AppleAccountDeviceProfile.DoHttpAsync(
            _http, method, rawUrl, headers, body, cancellationToken);
        SyncClockFromResponse(rawUrl, respHeaders);
        session.Cookies.UpdateFromHeaders(rawUrl, respHeaders);
        return (status, respHeaders, respBody);
    }

    /// <summary>
    /// Checks subscription status from cached session metadata first, then
    /// online via account-flags when unknown or apparently expired.
    /// </summary>
    public async Task<AppleSubscriptionStatus> SubscriptionStatusAsync(
        AppleAccountStoreSession session, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        AppleSubscriptionStatus? staleLocal = null;
        if (session.Account.Count > 0)
        {
            var local = AppleAccountSessionStatus.EvaluateSubscriptionStatus(session.Account, now, "session");
            if (local.Active is not null)
            {
                if (local.Active.Value || local.State != "expired")
                {
                    return local;
                }

                staleLocal = local;
            }
        }

        Dictionary<string, object?> bag;
        try
        {
            bag = await LoadBagAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            if (staleLocal is not null)
            {
                return staleLocal;
            }

            return new AppleSubscriptionStatus { State = "unavailable", Reason = ex.Message };
        }

        foreach (var endpoint in new[] { AppleAccountSessionStatus.AccountFlagsEndpoint })
        {
            var rawUrl = bag.TryGetValue(endpoint, out var urlValue) ? urlValue as string ?? string.Empty : string.Empty;
            if (!rawUrl.StartsWith("https://", StringComparison.Ordinal))
            {
                continue;
            }

            int status;
            byte[] body;
            try
            {
                (status, _, body) = await RequestAsync(
                    session, "GET", rawUrl,
                    new Dictionary<string, string> { ["Accept"] = "application/json, text/xml, */*" },
                    null, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                continue;
            }

            if (status is 401 or 403)
            {
                throw new AppleSessionExpiredException($"account: store session expired: HTTP {status}");
            }

            if (status != 200 || body.Length == 0)
            {
                continue;
            }

            Dictionary<string, object?> doc;
            try
            {
                doc = DecodeJsonOrPlistDict(body);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                continue;
            }

            if (AppleAccountSessionStatus.ClassifySessionFailure(status, doc) is { } failure)
            {
                throw new AppleSessionExpiredException($"account: store session expired: {failure.Reason}");
            }

            var evaluated = AppleAccountSessionStatus.EvaluateSubscriptionStatus(doc, now, endpoint);
            if (evaluated.Active is not null)
            {
                if (evaluated.Active.Value)
                {
                    if (session.Account.Count == 0)
                    {
                        session.Account = [];
                    }

                    session.Account["subscriptionStatus"] = doc;
                }

                return evaluated;
            }

            if (doc.TryGetValue("accountFlags", out var flagsValue) && flagsValue is Dictionary<string, object?> flags)
            {
                if (session.Account.Count == 0)
                {
                    session.Account = [];
                }

                session.Account["accountFlags"] = flags;
                if (staleLocal is not null)
                {
                    return staleLocal;
                }

                evaluated.State = "account_ok";
                return evaluated;
            }
        }

        return staleLocal ?? new AppleSubscriptionStatus
        {
            State = "unavailable",
            Source = "none",
            Reason = "subscription endpoint unavailable",
        };
    }

    internal static Dictionary<string, object?> DecodeJsonOrPlistDict(byte[] body)
    {
        var text = Encoding.UTF8.GetString(body);
        var trimmed = text.TrimStart(' ', '\t', '\r', '\n');
        if (trimmed.Length == 0)
        {
            return [];
        }

        if (trimmed[0] == '{')
        {
            using var doc = JsonDocument.Parse(trimmed);
            return AppleAccountDeviceProfile.JsonToDictionary(doc.RootElement);
        }

        if (trimmed[0] == '<')
        {
            return AppleFairPlayPlist.UnmarshalXmlDict(body);
        }

        throw new ArgumentException("account: response is neither JSON nor XML plist");
    }

    internal static string StringField(IReadOnlyDictionary<string, object?>? map, string key)
    {
        if (map is null || !map.TryGetValue(key, out var value))
        {
            return string.Empty;
        }

        return value switch
        {
            string text => text,
            double real => ((long)real).ToString(CultureInfo.InvariantCulture),
            long integer => integer.ToString(CultureInfo.InvariantCulture),
            int integer => integer.ToString(CultureInfo.InvariantCulture),
            ulong unsigned => unsigned.ToString(CultureInfo.InvariantCulture),
            _ => string.Empty,
        };
    }

    internal static double PositiveFloatField(IReadOnlyDictionary<string, object?> map, params string[] keys)
    {
        foreach (var key in keys)
        {
            switch (map.GetValueOrDefault(key))
            {
                case double real when real > 0:
                    return real;
                case long integer when integer > 0:
                    return integer;
                case int integer when integer > 0:
                    return integer;
            }
        }

        return 0;
    }

    internal static string FirstNonEmpty(params string[] values)
    {
        foreach (var value in values)
        {
            if (value.Length > 0)
            {
                return value;
            }
        }

        return string.Empty;
    }
}
