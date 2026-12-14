// Ported from amcore-hiro-go v1.2.0 account/profile.go.
// SyngUp/amcore-hiro-go commit b7345e4325ddd281b621d4f9f2cde5058dc361b0.
// Modified 2026-12-12: translated from Go to C#. Upstream is licensed under
// the GNU AGPL v3; see LICENSE.amcore-hiro-go.txt in the sibling FairPlay
// directory.

using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeezSpoTag.Services.Download.Apple.FairPlay;

namespace DeezSpoTag.Services.Download.Apple.Account;

/// <summary>Options for explicit GSA/GSD Store device provisioning.</summary>
public sealed class AppleProvisionStoreOptions
{
    public string? Storefront { get; init; }
    public string? StartUrl { get; init; }
    public Dictionary<string, string>? StartHeaders { get; init; }
    public DateTimeOffset? Now { get; init; }
}

/// <summary>Options for login-triggered AMD-Action::SP provisioning.</summary>
public sealed class AppleProvisionChallengeOptions
{
    public string? Storefront { get; init; }
    public string? FinishUrl { get; init; }
    public string? UserAgent { get; init; }
    public string? Locale { get; init; }
    public DateTimeOffset? Now { get; init; }
}

/// <summary>Provisioned Apple device profile (device.json compatible).</summary>
public sealed class AppleAccountDeviceProfile
{
    public const string GsaLookupUrl = "https://gsa.apple.com/grandslam/GsService2/lookup";
    public const string StoreBagUrl = "https://init.itunes.apple.com/bag.xml?ix=6";
    public const string DefaultAgent = "Music/6.0 Android/14 model/Pixel 8 build/1447 (dt:66)";
    public const string DefaultStorefront = "143441-1,29";
    private const string AndroidControlUa = "AppleMusic/6.0";

    public string AndroidId { get; set; } = string.Empty;
    public string Guid { get; set; } = string.Empty;
    public AppleAccountStateBody State { get; set; } = new();
    public string Storefront { get; set; } = DefaultStorefront;
    public string StoreGuid { get; set; } = string.Empty;
    public string DeviceId { get; set; } = string.Empty;
    public string LocalUserHash { get; set; } = string.Empty;
    public string RoutingInfo { get; set; } = string.Empty;
    public string PlatformName { get; set; } = "store";
    public string Agent { get; set; } = string.Empty;

    /// <summary>
    /// Returns this profile's User-Agent, deriving a deterministic per-device
    /// Android User-Agent when Agent is unset.
    /// </summary>
    public string GetUserAgent()
    {
        var isAndroid = string.IsNullOrEmpty(PlatformName)
            || string.Equals(PlatformName, "store", StringComparison.OrdinalIgnoreCase)
            || string.Equals(PlatformName, "android", StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(Agent))
        {
            return isAndroid ? AppleFairPlayIdentity.NormalizeAndroidUserAgent(Agent) : Agent;
        }

        return isAndroid ? AppleFairPlayIdentity.AndroidUserAgent(AndroidId) : DefaultAgent;
    }

    /// <summary>Returns the 12-char uppercase hex Android store GUID.</summary>
    public string StoreID()
    {
        var value = StoreGuid;
        if (value.Length == 0 && Guid.Length == 12)
        {
            value = Guid;
        }

        if (value.Length == 12)
        {
            return value.ToUpperInvariant();
        }

        if (AndroidId.Length == 0)
        {
            throw new InvalidOperationException("auth: store requests need a 12-character store GUID");
        }

        return AppleFairPlayIdentity.StoreGuidFromAndroidId(AndroidId);
    }

    /// <summary>Returns the 36-char UUID-shaped device identifier.</summary>
    public string StoreDeviceID()
    {
        if (DeviceId.Length == 36)
        {
            return DeviceId;
        }

        if (AndroidId.Length == 0)
        {
            throw new InvalidOperationException("auth: store requests need a 36-character device id");
        }

        return AppleFairPlayIdentity.DeviceIdFromAndroidId(AndroidId);
    }

    /// <summary>Extracts the 16-byte AES device key from the store profile state.</summary>
    public byte[] DeviceKey()
    {
        if (State.Profile != AppleAccountStateBody.ProfileStore)
        {
            throw new InvalidOperationException($"auth: unsupported ADI profile 0x{State.Profile:x} (store profile required)");
        }

        var decoded = AppleAccountStateBody.DecodeStoreSecondary(State.Secondary);
        return AppleAccountStateBody.DecodeStoreDeviceKey(decoded);
    }

    /// <summary>Returns the base64-encoded 60-byte profile_data (X-Apple-AMD-M).</summary>
    public string MachineIDHeader() => AppleAccountStateBody.MachineIdHeader(State.ProfileData);

    /// <summary>Computes the X-Apple-AMD OTP header at the given unix time.</summary>
    public string OtpHeader(long unixSeconds)
    {
        if (State.Profile != AppleAccountStateBody.ProfileStore)
        {
            throw new InvalidOperationException($"auth: unsupported ADI profile 0x{State.Profile:x} (store profile required)");
        }

        var seed = State.Seed();
        var counter = AppleAccountStateBody.TimeCounter(unixSeconds);
        var payload = AppleAccountStateBody.GenerateStoreOtp(seed, counter, DeviceKey());
        return AppleAccountStateBody.StoreOtpHeader(payload);
    }

    internal AppleAccountDeviceProfileJson ToJson() => new()
    {
        AndroidId = AndroidId,
        DeviceId = DeviceId,
        StoreGuid = StoreGuid,
        Guid = Guid,
        Storefront = Storefront,
        LocalUserHash = LocalUserHash,
        RoutingInfo = RoutingInfo,
        PlatformName = PlatformName,
        UserAgent = Agent,
        State = State.ToJson(),
    };

    internal static AppleAccountDeviceProfile FromJson(AppleAccountDeviceProfileJson json)
    {
        var storefront = string.IsNullOrEmpty(json.Storefront) ? DefaultStorefront : json.Storefront;
        var platformName = string.IsNullOrEmpty(json.PlatformName) ? "store" : json.PlatformName;
        return new AppleAccountDeviceProfile
        {
            AndroidId = json.AndroidId,
            Guid = json.Guid,
            State = AppleAccountStateBody.FromJson(json.State),
            Storefront = storefront,
            StoreGuid = json.StoreGuid,
            DeviceId = json.DeviceId,
            LocalUserHash = json.LocalUserHash,
            RoutingInfo = json.RoutingInfo,
            PlatformName = platformName,
            Agent = json.UserAgent,
        };
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>Reads a device.json file from disk.</summary>
    public static AppleAccountDeviceProfile LoadProfile(string path)
    {
        var json = JsonSerializer.Deserialize<AppleAccountDeviceProfileJson>(File.ReadAllText(path), JsonOptions)
            ?? throw new InvalidOperationException("auth: empty device profile");
        return FromJson(json);
    }

    /// <summary>Atomically writes a device.json file (0600) to disk.</summary>
    public void SaveProfile(string path)
    {
        var raw = JsonSerializer.SerializeToUtf8Bytes(ToJson(), JsonOptions);
        WriteFileAtomic(path, raw, 384); // 0o600
    }

    internal static void WriteFileAtomic(string path, byte[] data, int unixMode)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
        Directory.CreateDirectory(directory);
        SetUnixMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var tempSuffix = System.Guid.NewGuid().ToString("N");
        var tempPath = Path.Combine(directory, $".{Path.GetFileName(path)}.{tempSuffix}.tmp");
        try
        {
            File.WriteAllBytes(tempPath, data);
            SetUnixMode(tempPath, (UnixFileMode)unixMode);
            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    private static void SetUnixMode(string path, UnixFileMode mode)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            try
            {
                File.SetUnixFileMode(path, mode);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Best effort: ACLs on some filesystems/VFS do not support modes.
            }
        }
    }

    internal static Dictionary<string, object?> DecodePlistOrJson(byte[] body)
    {
        var text = Encoding.UTF8.GetString(body);
        var trimmed = text.TrimStart(' ', '\t', '\r', '\n');
        if (trimmed.Length == 0)
        {
            throw new ArgumentException("auth: empty response body", nameof(body));
        }

        if (trimmed[0] == '{')
        {
            using var doc = JsonDocument.Parse(trimmed);
            return JsonToDictionary(doc.RootElement);
        }

        return AppleFairPlayPlist.UnmarshalXmlDict(Encoding.UTF8.GetBytes(trimmed));
    }

    internal static Dictionary<string, object?> JsonToDictionary(JsonElement element)
    {
        var result = new Dictionary<string, object?>();
        foreach (var property in element.EnumerateObject())
        {
            result[property.Name] = JsonToValue(property.Value);
        }

        return result;
    }

    internal static object? JsonToValue(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                return JsonToDictionary(element);
            case JsonValueKind.Array:
                return element.EnumerateArray().Select(JsonToValue).ToList();
            case JsonValueKind.String:
                return element.GetString();
            case JsonValueKind.Number:
                return element.TryGetInt64(out var integer) ? integer : element.GetDouble();
            case JsonValueKind.True:
                return true;
            case JsonValueKind.False:
                return false;
            default:
                return null;
        }
    }

    internal static byte[] ExtractBytesField(Dictionary<string, object?> doc, string key)
    {
        if (!doc.TryGetValue(key, out var value))
        {
            throw new ArgumentException($"auth: missing binary field \"{key}\"", nameof(doc));
        }

        switch (value)
        {
            case byte[] bytes:
                return bytes;
            case string text:
                {
                    var trimmed = text.Trim();
                    var remainder = trimmed.Length % 4;
                    if (remainder != 0)
                    {
                        trimmed = trimmed.PadRight(trimmed.Length + (4 - remainder), '=');
                    }

                    return Convert.FromBase64String(trimmed);
                }
            default:
                throw new ArgumentException($"auth: field \"{key}\" has unexpected type {value?.GetType().FullName ?? "null"}");
        }
    }

    internal static async Task<(int Status, HttpResponseHeaders Headers, byte[] Body)> DoHttpAsync(
        HttpClient client, string method, string url,
        IReadOnlyDictionary<string, string>? headers, byte[]? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (headers is not null)
        {
            foreach (var (key, value) in headers)
            {
                request.Headers.TryAddWithoutValidation(key, value);
            }
        }

        if (body is { Length: > 0 })
        {
            request.Content = new ByteArrayContent(body);
        }

        using var response = await client.SendAsync(request, cancellationToken);
        var data = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        return ((int)response.StatusCode, response.Headers, data);
    }

    internal static long? GetInt64Field(Dictionary<string, object?> doc, string key)
    {
        if (!doc.TryGetValue(key, out var value))
        {
            return null;
        }

        return value switch
        {
            long integer => integer,
            int integer => integer,
            double real => (long)real,
            ulong unsigned => unsigned <= long.MaxValue ? (long)unsigned : null,
            _ => null,
        };
    }

    private static void ValidateAppleHttpsUrl(string rawUrl, string label)
    {
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)
            || !AppleAccountGsaHttp.IsAppleHost(uri.Host))
        {
            throw new ArgumentException($"auth: unexpected {label} URL \"{rawUrl}\"");
        }
    }

    private static (byte[] HardwareHash, string StoreGuid, string DeviceId) ResolveStoreProvisionIdentity(
        AppleFairPlayDeviceIdentity identity)
    {
        if (!string.IsNullOrEmpty(identity.AndroidId))
        {
            var deviceId = !string.IsNullOrEmpty(identity.DeviceId)
                ? identity.DeviceId
                : AppleFairPlayIdentity.DeviceIdFromAndroidId(identity.AndroidId);
            return (
                identity.GetHardwareHash(),
                AppleFairPlayIdentity.StoreGuidFromAndroidId(identity.AndroidId),
                deviceId);
        }

        var seed = !string.IsNullOrEmpty(identity.DeviceId) ? identity.DeviceId : identity.Guid;
        if (string.IsNullOrEmpty(seed))
        {
            throw new ArgumentException("auth: store provisioning needs a device id or android id");
        }

        var hwHash = SHA1.HashData(Encoding.UTF8.GetBytes("hiro:hardware:v1:" + seed));
        var storeGuid = identity.Guid.Length == 12
            ? identity.Guid.ToUpperInvariant()
            : Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes("hiro:store-guid:v1:" + seed)))[..12].ToUpperInvariant();
        if (string.IsNullOrEmpty(identity.DeviceId))
        {
            throw new ArgumentException("auth: store provisioning needs a device id or android id");
        }

        return (hwHash, storeGuid, identity.DeviceId);
    }

    private static AppleStoreProvisioningSession StartStoreProvisioningSession(
        byte[] spim, byte[] hwHash, DateTimeOffset now)
    {
        var entropy = new AppleProvisioningBodyEntropy(
            RandomNumberGenerator.GetBytes(32),
            RandomNumberGenerator.GetBytes(20),
            RandomNumberGenerator.GetBytes(20),
            RandomNumberGenerator.GetBytes(12));
        return new AppleStoreProvisioningSession(
            spim,
            RandomNumberGenerator.GetBytes(64),
            hwHash,
            entropy,
            RandomNumberGenerator.GetBytes(16),
            (uint)now.ToUnixTimeSeconds());
    }

    private static async Task<AppleAccountDeviceProfile> FinishStoreSessionAsync(
        HttpClient httpClient, AppleStoreProvisioningSession session, string finishUrl,
        IReadOnlyDictionary<string, string> adiHeaders, string storeGuid,
        AppleFairPlayDeviceIdentity identity, string storefront, string deviceId,
        string localUserHash, string agent, CancellationToken cancellationToken)
    {
        var finishRequest = AppleFairPlayPlist.MarshalXml(new Dictionary<string, object?>
        {
            ["clientData"] = Convert.ToBase64String(session.Request()),
            ["guid"] = storeGuid,
        });
        var (status, _, body) = await DoHttpAsync(
            httpClient, "POST", finishUrl, adiHeaders, finishRequest, cancellationToken);
        if (status != 200)
        {
            throw new InvalidOperationException($"auth: finish provisioning failed (HTTP {status})");
        }

        var finished = DecodePlistOrJson(body);
        var trustKey = ExtractBytesField(finished, "transportKey");
        var settingInfo = ExtractBytesField(finished, "settingInfo");
        var state = session.Finish(settingInfo, trustKey);
        return new AppleAccountDeviceProfile
        {
            AndroidId = identity.AndroidId,
            Guid = identity.Guid,
            State = state,
            Storefront = storefront,
            StoreGuid = storeGuid,
            DeviceId = deviceIDOrFallback(deviceId, identity),
            LocalUserHash = localUserHash,
            PlatformName = "store",
            Agent = agent,
        };
    }

    private static string deviceIDOrFallback(string deviceId, AppleFairPlayDeviceIdentity identity)
        => !string.IsNullOrEmpty(deviceId) ? deviceId : identity.DeviceId;

    /// <summary>
    /// Performs explicit Apple Store ADI provisioning (bag, GSA lookup/start,
    /// amd-finish-provisioning) and returns a ready Store device profile.
    /// </summary>
    public static async Task<AppleAccountDeviceProfile> ProvisionStoreAsync(
        HttpClient httpClient, AppleFairPlayDeviceIdentity identity, string? storefront,
        AppleProvisionStoreOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= new AppleProvisionStoreOptions();
        storefront = string.IsNullOrEmpty(storefront) ? (options.Storefront ?? DefaultStorefront) : storefront;
        if (string.IsNullOrEmpty(storefront))
        {
            storefront = DefaultStorefront;
        }

        var (hwHash, storeGuid, deviceId) = ResolveStoreProvisionIdentity(identity);
        var now = (options.Now ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var storeAgent = AppleFairPlayIdentity.AndroidUserAgent(identity.AndroidId);
        var (locale, timeZone) = AppleAccountStorefront.StorefrontRegion(storefront);
        var localUserHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(deviceId))).ToLowerInvariant();

        var adiHeaders = new Dictionary<string, string>
        {
            ["User-Agent"] = storeAgent,
            ["Content-Type"] = "application/x-apple-plist",
            ["Accept-Language"] = locale.Replace('_', '-'),
        };
        var controlHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["User-Agent"] = AndroidControlUa,
            ["Content-Type"] = "application/x-www-form-urlencoded",
            ["X-Mme-Device-Id"] = deviceId,
            ["X-Apple-I-MD-LU"] = localUserHash,
            ["X-Apple-Client-App-Name"] = "Music",
            ["X-Apple-I-Client-Time"] = now.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            ["X-Apple-I-TimeZone"] = timeZone,
            ["X-Apple-Locale"] = locale,
            ["X-MMe-Client-Info"] = AppleFairPlayIdentity.AndroidClientInfo(identity.AndroidId),
        };

        var (bagStatus, _, bagBody) = await DoHttpAsync(
            httpClient, "GET", StoreBagUrl, adiHeaders, null, cancellationToken);
        if (bagStatus != 200)
        {
            throw new InvalidOperationException($"auth: bag request failed (HTTP {bagStatus})");
        }

        var bag = DecodePlistOrJson(bagBody);
        if (bag.TryGetValue("urlBag", out var urlBagValue) && urlBagValue is Dictionary<string, object?> urlBag)
        {
            bag = urlBag;
        }

        var finishUrl = bag.TryGetValue("amd-finish-provisioning", out var finishValue)
            ? finishValue as string ?? string.Empty
            : string.Empty;
        if (finishUrl.Length == 0)
        {
            throw new InvalidOperationException("auth: bag missing amd-finish-provisioning");
        }

        ValidateAppleHttpsUrl(finishUrl, "amd-finish-provisioning");

        using var gsaClient = AppleAccountGsaHttp.CreateGsaHttpClient();
        var startUrl = options.StartUrl?.Trim() ?? string.Empty;
        if (startUrl.Length == 0)
        {
            int lookupStatus;
            byte[] lookupBody;
            try
            {
                (lookupStatus, _, lookupBody) = await DoHttpAsync(
                    gsaClient, "GET", GsaLookupUrl, controlHeaders, null, cancellationToken);
            }
            catch (HttpRequestException ex)
            {
                throw new InvalidOperationException(
                    $"auth: GSA lookup: {AppleAccountGsaHttp.AnnotateGsaTlsError(ex)}", ex);
            }

            if (lookupStatus != 200)
            {
                throw new InvalidOperationException($"auth: GSA lookup failed (HTTP {lookupStatus})");
            }

            var lookup = DecodePlistOrJson(lookupBody);
            if (lookup.TryGetValue("urls", out var urlsValue) && urlsValue is Dictionary<string, object?> urls
                && urls.TryGetValue("midStartProvisioning", out var startValue))
            {
                startUrl = startValue as string ?? string.Empty;
            }

            if (startUrl.Length == 0)
            {
                throw new InvalidOperationException("auth: GSA lookup missing midStartProvisioning");
            }
        }

        if (!Uri.TryCreate(startUrl, UriKind.Absolute, out var parsedStart)
            || !string.Equals(parsedStart.Scheme, "https", StringComparison.OrdinalIgnoreCase)
            || !AppleAccountGsaHttp.IsAppleHost(parsedStart.Host))
        {
            throw new ArgumentException($"auth: unexpected midStartProvisioning URL \"{startUrl}\"");
        }

        if (options.StartHeaders is not null)
        {
            foreach (var (key, value) in options.StartHeaders)
            {
                controlHeaders.Remove(key);
                controlHeaders[key] = value;
            }
        }

        var effectiveLocalUserHash = controlHeaders.TryGetValue("X-Apple-I-MD-LU", out var luValue)
            ? luValue
            : localUserHash;

        var emptyRequest = AppleFairPlayPlist.MarshalXml(new Dictionary<string, object?>
        {
            ["Header"] = new Dictionary<string, object?>(),
            ["Request"] = new Dictionary<string, object?>(),
        });
        var useGsaRoots = AppleAccountGsaHttp.IsAppleGsaHost(parsedStart.Host);
        var startClient = useGsaRoots ? gsaClient : httpClient;
        int startStatus;
        byte[] startBody;
        try
        {
            (startStatus, _, startBody) = await DoHttpAsync(
                startClient, "POST", startUrl, controlHeaders, emptyRequest, cancellationToken);
        }
        catch (HttpRequestException ex) when (useGsaRoots)
        {
            throw new InvalidOperationException(
                $"auth: start provisioning: {AppleAccountGsaHttp.AnnotateGsaTlsError(ex)}", ex);
        }

        if (startStatus != 200)
        {
            throw new InvalidOperationException($"auth: start provisioning failed (HTTP {startStatus})");
        }

        var startDoc = DecodePlistOrJson(startBody);
        if (!startDoc.TryGetValue("Response", out var responseValue)
            || responseValue is not Dictionary<string, object?> started)
        {
            throw new InvalidOperationException("auth: start provisioning missing Response");
        }

        if (started.TryGetValue("Status", out var statusValue)
            && statusValue is Dictionary<string, object?> statusMap
            && GetInt64Field(statusMap, "ec") is { } errorCode
            && errorCode != 0)
        {
            throw new InvalidOperationException($"auth: start provisioning rejected (ec={errorCode})");
        }

        var spim = ExtractBytesField(started, "spim");
        var session = StartStoreProvisioningSession(spim, hwHash, now);
        return await FinishStoreSessionAsync(
            httpClient, session, finishUrl, adiHeaders, storeGuid, identity, storefront,
            deviceId, effectiveLocalUserHash, storeAgent, cancellationToken);
    }

    /// <summary>
    /// Provisions a Store device profile directly from an AMD-Action::SP
    /// challenge received during native Android Store login.
    /// </summary>
    public static async Task<AppleAccountDeviceProfile> ProvisionStoreFromChallengeAsync(
        HttpClient httpClient, AppleFairPlayDeviceIdentity identity, byte[] spim,
        AppleProvisionChallengeOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (spim.Length == 0)
        {
            throw new ArgumentException("auth: empty SPIM challenge", nameof(spim));
        }

        options ??= new AppleProvisionChallengeOptions();
        var storefront = string.IsNullOrEmpty(options.Storefront) ? DefaultStorefront : options.Storefront!;
        var (hwHash, storeGuid, deviceId) = ResolveStoreProvisionIdentity(identity);
        var now = (options.Now ?? DateTimeOffset.UtcNow).ToUniversalTime();

        var agent = options.UserAgent?.Trim() ?? string.Empty;
        if (agent.Length == 0)
        {
            agent = !string.IsNullOrEmpty(identity.AndroidId)
                ? AppleFairPlayIdentity.AndroidUserAgent(identity.AndroidId)
                : DefaultAgent;
        }

        var language = options.Locale?.Trim() ?? string.Empty;
        if (language.Length == 0)
        {
            var (locale, _) = AppleAccountStorefront.StorefrontRegion(storefront);
            language = locale.Replace('_', '-');
        }
        else
        {
            language = language.Replace('_', '-');
        }

        var adiHeaders = new Dictionary<string, string>
        {
            ["User-Agent"] = agent,
            ["Content-Type"] = "application/x-apple-plist",
            ["Accept-Language"] = language,
        };

        var finishUrl = options.FinishUrl?.Trim() ?? string.Empty;
        if (finishUrl.Length == 0)
        {
            var (bagStatus, _, bagBody) = await DoHttpAsync(
                httpClient, "GET", StoreBagUrl, adiHeaders, null, cancellationToken);
            if (bagStatus != 200)
            {
                throw new InvalidOperationException($"auth: bag request failed (HTTP {bagStatus})");
            }

            var bag = DecodePlistOrJson(bagBody);
            if (bag.TryGetValue("urlBag", out var urlBagValue) && urlBagValue is Dictionary<string, object?> urlBag)
            {
                bag = urlBag;
            }

            finishUrl = bag.TryGetValue("amd-finish-provisioning", out var finishValue)
                ? finishValue as string ?? string.Empty
                : string.Empty;
        }

        if (finishUrl.Length == 0)
        {
            throw new InvalidOperationException("auth: store provisioning endpoint is missing");
        }

        ValidateAppleHttpsUrl(finishUrl, "amd-finish-provisioning");
        var session = StartStoreProvisioningSession(spim, hwHash, now);
        return await FinishStoreSessionAsync(
            httpClient, session, finishUrl, adiHeaders, storeGuid, identity, storefront,
            deviceId, string.Empty, agent, cancellationToken);
    }
}

internal sealed class AppleAccountDeviceProfileJson
{
    [JsonPropertyName("android_id")]
    public string AndroidId { get; set; } = string.Empty;

    [JsonPropertyName("device_id")]
    public string DeviceId { get; set; } = string.Empty;

    [JsonPropertyName("store_guid")]
    public string StoreGuid { get; set; } = string.Empty;

    [JsonPropertyName("guid")]
    public string Guid { get; set; } = string.Empty;

    [JsonPropertyName("storefront")]
    public string Storefront { get; set; } = string.Empty;

    [JsonPropertyName("local_user_hash")]
    public string LocalUserHash { get; set; } = string.Empty;

    [JsonPropertyName("routing_info")]
    public string RoutingInfo { get; set; } = string.Empty;

    [JsonPropertyName("platform_name")]
    public string PlatformName { get; set; } = string.Empty;

    [JsonPropertyName("user_agent")]
    public string UserAgent { get; set; } = string.Empty;

    [JsonPropertyName("state")]
    public AppleAccountStateBodyJson State { get; set; } = new();
}
