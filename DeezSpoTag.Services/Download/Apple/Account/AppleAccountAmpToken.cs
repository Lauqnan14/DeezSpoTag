// Ported from amcore-hiro-go v1.2.0 account/amp_token.go and account/slots.go.
// SyngUp/amcore-hiro-go commit b7345e4325ddd281b621d4f9f2cde5058dc361b0.
// Modified 2026-12-12: translated from Go to C#. Upstream is licensed under
// the GNU AGPL v3; see LICENSE.amcore-hiro-go.txt in the sibling FairPlay
// directory.

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DeezSpoTag.Services.Download.Apple.Account;

/// <summary>Exchanged Android API developer JWT and Media-User-Token.</summary>
public sealed record AppleAmpTokens(
    string ApiToken,
    string MediaUserToken,
    double ApiTokenExpiresAt,
    double AcquiredAt);

/// <summary>One remote device bound to an Apple ID (out of 10 max).</summary>
public sealed record AppleDeviceSlot(
    string Guid,
    string DeviceName,
    string ProductName,
    string RegisterDate,
    bool UnlinkDisabled,
    bool Removable,
    string DaysRemaining,
    bool IsCurrentDevice);

/// <summary>All remote device slots bound to an Apple ID.</summary>
public sealed record AppleDeviceSlotList(
    string Endpoint,
    string Pod,
    int Total,
    int Limit,
    int RemovableCount,
    int LockedCount,
    bool AtLimit,
    List<AppleDeviceSlot> Slots);

public sealed partial class AppleAccountStoreClient
{
    public const string SfApiTokenBaseUrl = "https://sf-api-token-service.itunes.apple.com/apiToken";
    public const string AmpTokenUrl = "https://play.itunes.apple.com/WebObjects/MZPlay.woa/wa/createMusicToken";
    public const string DefaultClientId = "musicAndroid";
    public const string DefaultBundleId = "com.apple.android.music";
    public static readonly TimeSpan DefaultTokenExpirySkew = TimeSpan.FromSeconds(300);

    public const string ManageDevicesSlotInfoPath = "/account/v1/devices/manageDevicesSlotInfo";
    public const string RemoveDeviceSlotPath = "/account/v1/devices/removeDeviceSlot/{guid}";
    public const string DefaultBuyHost = "buy.itunes.apple.com";
    public const int MaxDeviceSlots = 10;

    private static readonly string[] DefaultApiTokenSignedHeaders =
    [
        "x-apple-store-front",
        "x-apple-client-application",
        "x-request-timestamp",
        "x-apple-amd-m",
        "x-dsid",
    ];

    private static readonly string[] DefaultApiTokenSignedFields = ["clientId"];
    private static readonly Regex PodBuyHostRegex = new(@"^p\d+-buy\.itunes\.apple\.com$", RegexOptions.IgnoreCase);
    private static readonly Regex GuidUnsafeRegex = new(@"[\s/\\?#%]", RegexOptions.None);
    private static readonly Regex DigitsOnlyRegex = new(@"^\d+$", RegexOptions.None);

    /// <summary>Extracts the numeric JWT exp claim (Unix seconds) without verifying the token.</summary>
    public static bool TryParseJwtExp(string token, out double expiresAt)
    {
        expiresAt = 0;
        if (token.Count(c => c == '.') != 2)
        {
            return false;
        }

        var parts = token.Split('.');
        byte[] raw;
        try
        {
            var payload = parts[1].TrimEnd('=').Replace('-', '+').Replace('_', '/');
            var remainder = payload.Length % 4;
            if (remainder == 1)
            {
                return false;
            }

            if (remainder > 0)
            {
                payload = payload.PadRight(payload.Length + (4 - remainder), '=');
            }

            raw = Convert.FromBase64String(payload);
        }
        catch (FormatException)
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (!doc.RootElement.TryGetProperty("exp", out var expElement)
                || expElement.ValueKind != JsonValueKind.Number
                || !expElement.TryGetDouble(out var exp)
                || exp <= 0)
            {
                return false;
            }

            expiresAt = exp;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Reports whether a token is non-empty and not expired within the skew window.</summary>
    public static bool IsApiTokenFresh(string token, double expiresAt, DateTimeOffset now, TimeSpan skew)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        var exp = expiresAt;
        if (exp <= 0)
        {
            if (!TryParseJwtExp(token, out var parsed))
            {
                return true;
            }

            exp = parsed;
        }

        if (now == default)
        {
            now = DateTimeOffset.UtcNow;
        }

        if (skew < TimeSpan.Zero)
        {
            skew = TimeSpan.Zero;
        }

        return exp > now.ToUnixTimeSeconds() + skew.TotalSeconds;
    }

    private static (List<string> Headers, List<string> Fields) SignedActionsSpec(
        Dictionary<string, object?>? bag, string rawUrl, string section)
    {
        if (string.IsNullOrEmpty(section))
        {
            section = "apiToken";
        }

        var lastComponent = section;
        if (Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri))
        {
            var trimmed = uri.AbsolutePath.TrimEnd('/');
            if (trimmed.Length > 0)
            {
                var idx = trimmed.LastIndexOf('/');
                lastComponent = idx >= 0 ? trimmed[(idx + 1)..] : trimmed;
            }
        }

        if (bag is not null
            && bag.TryGetValue("signed-actions", out var signedValue)
            && signedValue is Dictionary<string, object?> signedActions
            && signedActions.TryGetValue(section, out var sectionValue)
            && sectionValue is Dictionary<string, object?> sectionMap
            && sectionMap.TryGetValue(lastComponent, out var entryValue)
            && entryValue is Dictionary<string, object?> entry)
        {
            return (ToStringSlice(entry.GetValueOrDefault("headers")), ToStringSlice(entry.GetValueOrDefault("fields")));
        }

        return ([.. DefaultApiTokenSignedHeaders], [.. DefaultApiTokenSignedFields]);
    }

    private static List<string> ToStringSlice(object? raw)
    {
        switch (raw)
        {
            case List<string> strings:
                return [.. strings];
            case List<object?> values:
                return values.Select(v => v?.ToString() ?? string.Empty).ToList();
            default:
                return [];
        }
    }

    /// <summary>
    /// Builds the SAP signed-actions payload by concatenating trimmed header
    /// values and query field values in bag-specified order without separators.
    /// </summary>
    public static byte[] BuildSignedActionsPayload(
        Dictionary<string, object?>? bag, string rawUrl,
        IReadOnlyDictionary<string, string> headers, string section)
    {
        var (specHeaders, specFields) = SignedActionsSpec(bag, rawUrl, section);
        var lowerHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in headers)
        {
            lowerHeaders[key] = value;
        }

        var query = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri))
        {
            foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                var key = eq >= 0 ? Uri.UnescapeDataString(pair[..eq]) : Uri.UnescapeDataString(pair);
                var value = eq >= 0 ? Uri.UnescapeDataString(pair[(eq + 1)..]) : string.Empty;
                if (!query.TryGetValue(key, out var list))
                {
                    query[key] = list = [];
                }

                list.Add(value);
            }
        }

        var builder = new StringBuilder();
        foreach (var header in specHeaders)
        {
            if (lowerHeaders.TryGetValue(header, out var value))
            {
                builder.Append(value.Trim());
            }
        }

        foreach (var field in specFields)
        {
            if (query.TryGetValue(field, out var values) && values.Count > 0)
            {
                builder.Append(values[0]);
            }
        }

        return Encoding.UTF8.GetBytes(builder.ToString());
    }

    /// <summary>Fetches an Android API developer JWT via the SAP-signed /apiToken endpoint.</summary>
    public async Task<string> ExchangeApiTokenAsync(
        AppleAccountStoreSession session, string? clientId, int version, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (string.IsNullOrEmpty(clientId))
        {
            clientId = DefaultClientId;
        }

        if (version <= 0)
        {
            version = 1;
        }

        Dictionary<string, object?>? bag = null;
        try
        {
            bag = await LoadBagAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Fall through with defaults, mirroring upstream's ignored bag error.
        }

        var baseUrl = SfApiTokenBaseUrl;
        if (bag is not null
            && bag.TryGetValue("sf-api-token-service-url", out var urlValue)
            && urlValue is string urlText
            && (urlText.StartsWith("https://", StringComparison.Ordinal) || urlText.StartsWith("http://", StringComparison.Ordinal)))
        {
            baseUrl = urlText;
        }

        var targetUrl = $"{baseUrl}?clientId={Uri.EscapeDataString(clientId)}&version={version}";
        var signHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string clientStorefront;
        lock (_lock)
        {
            clientStorefront = _storefront;
        }

        var storefront = FirstNonEmpty(session.Storefront, clientStorefront);
        if (storefront.Length > 0)
        {
            signHeaders["X-Apple-Store-Front"] = storefront;
        }

        var profile = Profile();
        if (profile is not null)
        {
            var machineId = profile.MachineIDHeader();
            if (machineId.Length > 0)
            {
                signHeaders["X-Apple-AMD-M"] = machineId;
            }
        }

        if (session.Dsid.Length > 0)
        {
            signHeaders["X-Dsid"] = session.Dsid;
        }

        var signData = BuildSignedActionsPayload(bag, targetUrl, signHeaders, "apiToken");
        var (status, _, respBody) = await RequestWithOptionsAsync(
            session, "GET", targetUrl,
            new Dictionary<string, string> { ["Accept"] = "*/*" },
            null,
            new AppleStoreRequestOptions { SignData = signData, HasSignData = true },
            cancellationToken);
        if (status != 200)
        {
            if (AppleAccountSessionStatus.ClassifySessionFailure(status, null) is { } failure)
            {
                throw new AppleSessionExpiredException($"account: store session expired: apiToken {failure.Reason}");
            }

            throw new InvalidOperationException($"auth: apiToken HTTP {status}");
        }

        using var doc = JsonDocument.Parse(respBody);
        var token = doc.RootElement.TryGetProperty("token", out var tokenElement) && tokenElement.ValueKind == JsonValueKind.String
            ? tokenElement.GetString() ?? string.Empty
            : string.Empty;
        if (token.Length == 0)
        {
            throw new InvalidOperationException("auth: apiToken returned no token");
        }

        return token;
    }

    /// <summary>Exchanges an API token assertion for a Media-User-Token via createMusicToken.</summary>
    public async Task<string> ExchangeMediaUserTokenAsync(
        AppleAccountStoreSession session, string assertion, DateTimeOffset now,
        string? bundleId = null, string? bundleVersion = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (string.IsNullOrWhiteSpace(assertion))
        {
            throw new ArgumentException("auth: empty assertion token", nameof(assertion));
        }

        if (now == default)
        {
            now = DateTimeOffset.UtcNow;
        }

        if (string.IsNullOrEmpty(bundleId))
        {
            bundleId = DefaultBundleId;
        }

        if (string.IsNullOrEmpty(bundleVersion))
        {
            bundleVersion = AppleAccountDeviceProfile.DefaultAgent;
        }

        Dictionary<string, object?>? bag = null;
        try
        {
            bag = await LoadBagAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Fall through with defaults.
        }

        var targetUrl = AmpTokenUrl;
        if (bag is not null
            && bag.TryGetValue("createMusicToken", out var urlValue)
            && urlValue is string urlText
            && (urlText.StartsWith("https://", StringComparison.Ordinal) || urlText.StartsWith("http://", StringComparison.Ordinal)))
        {
            targetUrl = urlText;
        }

        var profile = Profile();
        var guid = FirstNonEmpty(session.Guid, profile?.Guid ?? string.Empty);
        var body = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, string>
        {
            ["guid"] = guid,
            ["assertion"] = assertion,
            ["tcc-acceptance-date"] = now.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
        });
        var headers = new Dictionary<string, string>
        {
            ["Content-Type"] = "application/json; charset=UTF-8",
            ["X-Apple-Requesting-Bundle-Id"] = bundleId,
            ["X-Apple-Requesting-Bundle-Version"] = bundleVersion,
            ["Accept"] = "application/json",
        };
        var (status, _, respBody) = await RequestWithOptionsAsync(
            session, "POST", targetUrl, headers, body,
            new AppleStoreRequestOptions { NoSign = true }, cancellationToken);
        if (status != 200)
        {
            if (AppleAccountSessionStatus.ClassifySessionFailure(status, null) is { } failure)
            {
                throw new AppleSessionExpiredException($"account: store session expired: createMusicToken {failure.Reason}");
            }

            throw new InvalidOperationException($"auth: createMusicToken HTTP {status}");
        }

        var doc = AppleAccountDeviceProfile.DecodePlistOrJson(respBody);
        return ExtractMediaToken(status, doc);
    }

    internal static string ExtractMediaToken(int status, Dictionary<string, object?> doc)
    {
        if (doc.TryGetValue("token", out var tokenValue) && tokenValue is string token && token.Length > 0)
        {
            return token;
        }

        foreach (var (key, value) in doc)
        {
            if (key.EndsWith("_token", StringComparison.Ordinal) && value is string suffixToken && suffixToken.Length > 0)
            {
                return suffixToken;
            }
        }

        if (AppleAccountSessionStatus.ClassifySessionFailure(status, doc) is { } failure)
        {
            throw new AppleSessionExpiredException($"account: store session expired: createMusicToken {failure.Reason}");
        }

        var customerMessage = StringField(doc, "customerMessage");
        var failureType = StringField(doc, "failureType");
        if (customerMessage.Length > 0 || failureType.Length > 0)
        {
            throw new InvalidOperationException(
                $"auth: createMusicToken refused (failure={(failureType.Length > 0 ? failureType : "-")}, message={(customerMessage.Length > 0 ? customerMessage : "-")})");
        }

        throw new InvalidOperationException("auth: createMusicToken returned no token");
    }

    /// <summary>
    /// Runs the full AMP token chain: EnsureSAP, apiToken exchange, then
    /// unsigned createMusicToken exchange.
    /// </summary>
    public async Task<AppleAmpTokens> AcquireAmpTokensAsync(
        AppleAccountStoreSession session, CancellationToken cancellationToken = default)
    {
        try
        {
            await EnsureSapAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException($"auth: open SAP for AMP tokens: {ex.Message}", ex);
        }

        var now = DateTimeOffset.UtcNow;
        var apiToken = await ExchangeApiTokenAsync(session, DefaultClientId, 1, cancellationToken);
        var mediaUserToken = await ExchangeMediaUserTokenAsync(
            session, apiToken, ServerNow(), DefaultBundleId, AppleAccountDeviceProfile.DefaultAgent, cancellationToken);
        TryParseJwtExp(apiToken, out var expiresAt);
        return new AppleAmpTokens(apiToken, mediaUserToken, expiresAt, now.ToUnixTimeSeconds());
    }

    // ---- Device slots ----

    /// <summary>Extracts the numeric Apple Store pod ID from session cookies.</summary>
    public static string ResolveStorePod(AppleAccountStoreSession? session)
    {
        if (session?.Cookies is null)
        {
            return string.Empty;
        }

        foreach (var cookie in session.Cookies.All())
        {
            var name = cookie.Name.Trim().ToLowerInvariant();
            if ((name is "itspod" or "pod") && DigitsOnlyRegex.IsMatch(cookie.Value.Trim()))
            {
                return cookie.Value.Trim();
            }
        }

        return string.Empty;
    }

    private static string ApplyPodToBuyUrl(string rawUrl, string pod)
    {
        pod = pod.Trim();
        if (pod.Length == 0 || !DigitsOnlyRegex.IsMatch(pod))
        {
            return rawUrl;
        }

        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Host, DefaultBuyHost, StringComparison.OrdinalIgnoreCase))
        {
            return rawUrl;
        }

        var host = $"p{pod}-{DefaultBuyHost}";
        if (!uri.IsDefaultPort)
        {
            host += $":{uri.Port}";
        }

        return new UriBuilder(uri) { Host = host }.Uri.ToString();
    }

    private static (string ListUrl, string RemoveTemplate) ResolveDeviceSlotUrls(
        string pod, Dictionary<string, object?>? bag)
    {
        pod = pod.Trim();
        if (pod.Length > 0 && !DigitsOnlyRegex.IsMatch(pod))
        {
            throw new ArgumentException($"account: invalid pod identifier \"{pod}\"", nameof(pod));
        }

        var defaultHost = pod.Length > 0 ? $"p{pod}-{DefaultBuyHost}" : DefaultBuyHost;
        var bagList = bag is not null && bag.TryGetValue("manageDevicesSlotInfo", out var listValue) ? listValue as string ?? string.Empty : string.Empty;
        var bagRemove = bag is not null && bag.TryGetValue("removeDeviceSlot", out var removeValue) ? removeValue as string ?? string.Empty : string.Empty;
        var bagSummary = bag is not null && bag.TryGetValue("accountSummary", out var summaryValue) ? summaryValue as string ?? string.Empty : string.Empty;

        var derivedHost = defaultHost;
        foreach (var candidate in new[] { bagRemove, bagSummary })
        {
            if (!candidate.StartsWith("https://", StringComparison.Ordinal))
            {
                continue;
            }

            if (Uri.TryCreate(candidate, UriKind.Absolute, out var candidateUri))
            {
                var host = candidateUri.Host.ToLowerInvariant();
                if (PodBuyHostRegex.IsMatch(host))
                {
                    derivedHost = host;
                    break;
                }

                if (host == DefaultBuyHost && pod.Length == 0)
                {
                    derivedHost = host;
                }
            }
        }

        var listUrl = bagList.StartsWith("https://", StringComparison.Ordinal)
            ? ApplyPodToBuyUrl(bagList, pod)
            : $"https://{derivedHost}{ManageDevicesSlotInfoPath}";
        var removeTemplate = bagRemove.StartsWith("https://", StringComparison.Ordinal)
            ? ApplyPodToBuyUrl(bagRemove, pod)
            : $"https://{derivedHost}{RemoveDeviceSlotPath}";
        return (listUrl, removeTemplate);
    }

    private static string FormatRemoveSlotUrl(string template, string guid)
    {
        var clean = guid.Trim();
        if (clean.Length == 0)
        {
            throw new ArgumentException("account: device slot guid must not be empty", nameof(guid));
        }

        if (GuidUnsafeRegex.IsMatch(clean))
        {
            throw new ArgumentException("account: device slot guid contains invalid URL characters", nameof(guid));
        }

        var encoded = Uri.EscapeDataString(clean);
        if (template.Contains("{guid}", StringComparison.Ordinal))
        {
            return template.Replace("{guid}", encoded, StringComparison.Ordinal);
        }

        if (template.Contains("%7Bguid%7D", StringComparison.OrdinalIgnoreCase))
        {
            return Regex.Replace(template, "%7Bguid%7D", encoded, RegexOptions.IgnoreCase);
        }

        return template.TrimEnd('/') + "/" + encoded;
    }

    private static bool IsReauthRequired(int status, Dictionary<string, object?>? doc)
    {
        if (status == 401)
        {
            return true;
        }

        if (doc is null)
        {
            return false;
        }

        if (AppleAccountSessionStatus.CleanCode(doc.GetValueOrDefault("failureType")) == "5008")
        {
            return true;
        }

        if (StringField(doc, "errorMessageKey").Trim() == "MZCommerce.NoAuthorization")
        {
            return true;
        }

        if (doc.TryGetValue("dialog", out var dialogValue) && dialogValue is Dictionary<string, object?> dialog)
        {
            if (StringField(dialog, "explanationKey").Trim() == "AuthDialogAdaptor.AuthRequired_explanation")
            {
                return true;
            }

            if (string.Equals(StringField(dialog, "kind").Trim(), "authorization", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (doc.TryGetValue("metrics", out var metricsValue)
            && metricsValue is Dictionary<string, object?> metrics
            && StringField(metrics, "dialogId").Trim() == "MZFinance.AccountSummaryLoginRequired")
        {
            return true;
        }

        return false;
    }

    private static string ExtractRemoteError(Dictionary<string, object?>? doc)
    {
        if (doc is null)
        {
            return string.Empty;
        }

        var parts = new List<string>();
        var failure = AppleAccountSessionStatus.CleanCode(doc.GetValueOrDefault("failureType"));
        if (failure.Length > 0)
        {
            parts.Add("failureType=" + failure);
        }

        var errorCode = AppleAccountSessionStatus.CleanCode(doc.GetValueOrDefault("errorCode"));
        if (errorCode.Length > 0 && errorCode != "0")
        {
            parts.Add("errorCode=" + errorCode);
        }

        var status = AppleAccountSessionStatus.CleanCode(doc.GetValueOrDefault("status"));
        if (status.Length > 0 && status != "0")
        {
            parts.Add("status=" + status);
        }

        var messageKey = StringField(doc, "errorMessageKey").Trim();
        if (messageKey.Length > 0)
        {
            parts.Add("key=" + messageKey);
        }

        var message = FirstNonEmpty(
            StringField(doc, "customerMessage").Trim(),
            StringField(doc, "errorMessage").Trim(),
            StringField(doc, "message").Trim());
        if (message.Length > 0)
        {
            parts.Add(message);
        }

        return string.Join("; ", parts);
    }

    internal static List<AppleDeviceSlot> ParseDeviceSlotsResponse(
        int status, byte[] body, IReadOnlyDictionary<string, bool> localGuids)
    {
        Dictionary<string, object?>? doc = null;
        Exception? decodeError = null;
        try
        {
            doc = DecodeJsonOrPlistDict(body);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            decodeError = ex;
        }

        if (IsReauthRequired(status, doc))
        {
            throw new AppleReauthRequiredException("account: reauth required: device slot query requires fresh authentication");
        }

        if (status != 200)
        {
            var detail = ExtractRemoteError(doc);
            throw new InvalidOperationException(
                detail.Length > 0
                    ? $"account: list device slots HTTP {status}: {detail}"
                    : $"account: list device slots HTTP {status}");
        }

        if (decodeError is not null || doc is null)
        {
            throw new InvalidOperationException(
                $"account: decode device slots response: {decodeError?.Message ?? "missing document"}", decodeError);
        }

        if (!doc.TryGetValue("devicesSlotInfo", out var slotsValue) || slotsValue is not List<object?> rawSlots)
        {
            var detail = ExtractRemoteError(doc);
            if (detail.Length > 0)
            {
                throw new InvalidOperationException($"account: list device slots rejected: {detail}");
            }

            throw new InvalidOperationException("account: response missing devicesSlotInfo list");
        }

        var slots = new List<AppleDeviceSlot>();
        foreach (var item in rawSlots)
        {
            if (item is not Dictionary<string, object?> entry)
            {
                continue;
            }

            var guid = StringField(entry, "guid").Trim();
            if (guid.Length == 0)
            {
                continue;
            }

            var unlinkDisabled = entry.TryGetValue("isUnlinkDisabled", out var unlinkValue) && unlinkValue is bool flag && flag;
            slots.Add(new AppleDeviceSlot(
                guid,
                StringField(entry, "deviceName").Trim(),
                StringField(entry, "productName").Trim(),
                StringField(entry, "registerDate").Trim(),
                unlinkDisabled,
                !unlinkDisabled,
                AppleAccountSessionStatus.CleanCode(entry.GetValueOrDefault("daysRemaining")),
                localGuids.TryGetValue(guid.ToLowerInvariant(), out var isCurrent) && isCurrent));
        }

        slots.Sort((a, b) =>
        {
            var byDate = string.Compare(b.RegisterDate, a.RegisterDate, StringComparison.Ordinal);
            return byDate != 0 ? byDate : string.Compare(a.Guid.ToLowerInvariant(), b.Guid.ToLowerInvariant(), StringComparison.Ordinal);
        });
        return slots;
    }

    private async Task<(int Status, byte[] Body, string FinalUrl)> RequestAppleRedirectsAsync(
        AppleAccountStoreSession session, string method, string rawUrl,
        IReadOnlyDictionary<string, string> headers, byte[]? body, CancellationToken cancellationToken)
    {
        var current = rawUrl;
        for (var redirect = 0; redirect < 3; redirect++)
        {
            var (status, respHeaders, respBody) = await RequestAsync(
                session, method, current, headers, body, cancellationToken);
            if (status is not (301 or 302 or 303 or 307 or 308))
            {
                return (status, respBody, current);
            }

            var location = respHeaders.TryGetValues("Location", out var locations)
                ? locations.FirstOrDefault()?.Trim() ?? string.Empty
                : string.Empty;
            if (location.Length == 0)
            {
                return (status, respBody, current);
            }

            if (location.StartsWith("/", StringComparison.Ordinal)
                && Uri.TryCreate(current, UriKind.Absolute, out var currentUri))
            {
                location = $"{currentUri.Scheme}://{currentUri.Host}{location}";
            }

            if (!Uri.TryCreate(location, UriKind.Absolute, out var targetUri)
                || !string.Equals(targetUri.Scheme, "https", StringComparison.OrdinalIgnoreCase)
                || !targetUri.Host.EndsWith(".apple.com", StringComparison.OrdinalIgnoreCase))
            {
                return (status, respBody, current);
            }

            current = location;
        }

        throw new InvalidOperationException("account: too many redirects");
    }

    /// <summary>Queries all remote device slots bound to the session's Apple ID.</summary>
    public async Task<AppleDeviceSlotList> ListDeviceSlotsAsync(
        AppleAccountStoreSession session, CancellationToken cancellationToken = default)
    {
        Dictionary<string, object?>? bag = null;
        try
        {
            bag = await LoadBagAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Bag failures fall back to default endpoints.
        }

        try
        {
            await EnsureSapAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // SAP ensure failures are best-effort here, mirroring upstream.
        }

        var pod = ResolveStorePod(session);
        var (listUrl, _) = ResolveDeviceSlotUrls(pod, bag);
        var (status, body, finalUrl) = await RequestAppleRedirectsAsync(
            session, "GET", listUrl,
            new Dictionary<string, string> { ["Accept"] = "application/json" },
            null, cancellationToken);

        var localGuids = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var profile = Profile();
        if (profile is not null)
        {
            if (profile.Guid.Length > 0)
            {
                localGuids[profile.Guid.ToLowerInvariant()] = true;
            }

            if (profile.StoreGuid.Length > 0)
            {
                localGuids[profile.StoreGuid.ToLowerInvariant()] = true;
            }
        }

        var slots = ParseDeviceSlotsResponse(status, body, localGuids);
        var removable = slots.Count(s => s.Removable);
        return new AppleDeviceSlotList(
            finalUrl,
            pod,
            slots.Count,
            MaxDeviceSlots,
            removable,
            slots.Count - removable,
            slots.Count >= MaxDeviceSlots,
            slots);
    }

    /// <summary>Unbinds a single remote device slot by GUID.</summary>
    public async Task RemoveDeviceSlotAsync(
        AppleAccountStoreSession session, string guid, CancellationToken cancellationToken = default)
    {
        Dictionary<string, object?>? bag = null;
        try
        {
            bag = await LoadBagAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Bag failures fall back to default endpoints.
        }

        try
        {
            await EnsureSapAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // SAP ensure failures are best-effort here, mirroring upstream.
        }

        var pod = ResolveStorePod(session);
        var (_, removeTemplate) = ResolveDeviceSlotUrls(pod, bag);
        var targetUrl = FormatRemoveSlotUrl(removeTemplate, guid);
        var (status, body, _) = await RequestAppleRedirectsAsync(
            session, "POST", targetUrl,
            new Dictionary<string, string> { ["Accept"] = "application/json" },
            null, cancellationToken);

        Dictionary<string, object?>? doc = null;
        try
        {
            doc = DecodeJsonOrPlistDict(body);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            doc = null;
        }

        if (IsReauthRequired(status, doc))
        {
            throw new AppleReauthRequiredException("account: reauth required: device slot unbind requires fresh authentication");
        }

        if (status is not (200 or 204))
        {
            var detail = ExtractRemoteError(doc);
            throw new InvalidOperationException(
                detail.Length > 0
                    ? $"account: remove device slot HTTP {status}: {detail}"
                    : $"account: remove device slot HTTP {status}");
        }

        if (doc is not null)
        {
            var detail = ExtractRemoteError(doc);
            if (detail.Length > 0)
            {
                throw new InvalidOperationException($"account: remove device slot rejected: {detail}");
            }

            if (doc.TryGetValue("success", out var successValue) && successValue is bool success && !success)
            {
                throw new InvalidOperationException("account: remove device slot returned success=false");
            }

            if (doc.TryGetValue("removed", out var removedValue) && removedValue is bool removed && !removed)
            {
                throw new InvalidOperationException("account: remove device slot returned removed=false");
            }
        }
    }
}
