// Ported from amcore-hiro-go v1.2.0 account/session_status.go.
// SyngUp/amcore-hiro-go commit b7345e4325ddd281b621d4f9f2cde5058dc361b0.
// Modified 2026-12-12: translated from Go to C#. Upstream is licensed under
// the GNU AGPL v3; see LICENSE.amcore-hiro-go.txt in the sibling FairPlay
// directory.

using System.Globalization;

namespace DeezSpoTag.Services.Download.Apple.Account;

/// <summary>Apple rejected the stored Store session and re-login is required.</summary>
public sealed class AppleSessionExpiredException(string message, Exception? inner = null)
    : InvalidOperationException(message, inner);

/// <summary>Apple returned 3058 (10-device slot limit reached).</summary>
public sealed class AppleDeviceLimitReachedException(string message, Exception? inner = null)
    : InvalidOperationException(message, inner);

/// <summary>A sensitive endpoint requires fresh authentication (5008/401).</summary>
public sealed class AppleReauthRequiredException(string message, Exception? inner = null)
    : InvalidOperationException(message, inner);

/// <summary>Store login requires a two-factor verification code (-22947).</summary>
public sealed class AppleTwoFactorRequiredException(string message, Exception? inner = null)
    : InvalidOperationException(message, inner);

/// <summary>A supplied two-factor verification code was rejected.</summary>
public sealed class AppleTwoFactorCodeRejectedException(string message, Exception? inner = null)
    : InvalidOperationException(message, inner);

/// <summary>Classified store session expiry response.</summary>
public sealed record AppleSessionFailure(
    bool Expired,
    string Reason,
    int HttpStatus,
    string FailureType,
    string ErrorCode);

/// <summary>Summarized Apple Music subscription state.</summary>
public sealed class AppleSubscriptionStatus
{
    public bool? Active { get; set; }
    public string State { get; set; } = "unknown";
    public string RawStatus { get; set; } = string.Empty;
    public DateTimeOffset? ExpiresAt { get; set; }
    public bool IsFamily { get; set; }
    public string Reason { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
}

internal static class AppleAccountSessionStatus
{
    internal const string SubscriptionStatusEndpoint = "getSubscriptionStatusSrv";
    internal const string AccountFlagsEndpoint = "account-flags";

    private static readonly HashSet<string> SessionExpiredCodes =
        ["2002", "2019", "2034", "2042", "2059", "5000", "5002", "9006", "9610", "-5000", "401"];

    private static readonly HashSet<string> NonExpiredServiceCodes =
        ["3046", "3058", "3076", "3077", "5113", "-1002", "-29004", "-22947"];

    private static readonly HashSet<string> SubActiveStates =
        ["enabled", "active", "subscribed", "trial", "in_trial", "grace_period"];

    private static readonly HashSet<string> SubExpiredStates =
        ["expired", "lapsed", "billing_retry_expired"];

    private static readonly HashSet<string> SubInactiveStates =
        ["disabled", "inactive", "none", "not_subscribed", "notsubscribed", "unsubscribed", "canceled", "cancelled", "revoked", "suspended"];

    private static readonly string[] SafeAccountFlagKeys =
    [
        "isDisabledAccount",
        "isRestrictedAccount",
        "isInBadCredit",
        "isInRestrictedRegion",
        "isManagedAccount",
        "underThirteen",
        "hasAgreedToTerms",
        "isInFamily",
        "hasSubscriptionFamilySharingEnabled",
    ];

    private static readonly string[] SafeMusicSubscriptionKeys =
    [
        "status", "reason", "expirationDate", "isAutoRenewEnabled", "isInFreeTrial",
        "isInFreePeriod", "isFamilySubscription", "isPurchaser", "isActive",
        "isSubscribed", "active", "subscribed",
    ];

    private static readonly Dictionary<string, (string Title, string Next)> ServiceErrorHints = new()
    {
        ["-22947"] = ("Two-factor authentication (2FA) code required", "check your trusted device for the 6-digit code and submit it to complete sign-in"),
        ["-29004"] = ("Invalid device state", "verify or reprovision the store device profile"),
        ["3058"] = ("Authorized device slot limit reached", "remove an unused device slot to free capacity or reuse an already-enrolled device profile"),
        ["AMD-Action:subPlaybackDispatch:SM"] = ("AMD device/OTP verification rejected on subPlaybackDispatch", "check system clock synchronization, verify the store device profile, or re-authenticate"),
        ["5113"] = ("FairPlay subscription keybag/sbsync refresh refused", "verify the store device profile User-Agent carries (dt:66) and the account has an active subscription, then re-authenticate"),
        ["3076"] = ("Track is currently unavailable in this account's storefront or region", "verify storefront availability for this track"),
        ["3077"] = ("Playback asset unavailable for this account or storefront", "verify storefront availability for this track"),
        ["3046"] = ("Item playback not permitted in the current storefront or region", "verify that your account storefront matches the track region"),
        ["3006"] = ("Account authorization refused for playback", "re-authenticate to refresh account credentials and verify subscription eligibility"),
    };

    internal static string ServiceErrorHint(params object?[] codes)
    {
        foreach (var raw in codes)
        {
            var key = CleanCode(raw);
            if (key.Length == 0)
            {
                continue;
            }

            if (ServiceErrorHints.TryGetValue(key, out var entry))
            {
                return $"[{key}] {entry.Title}. Next: {entry.Next}";
            }

            if (key.StartsWith("AMD-Action:subPlaybackDispatch", StringComparison.Ordinal))
            {
                var fallback = ServiceErrorHints["AMD-Action:subPlaybackDispatch:SM"];
                return $"[{key}] {fallback.Title}. Next: {fallback.Next}";
            }
        }

        return string.Empty;
    }

    internal static Dictionary<string, bool>? SanitizeAccountFlags(object? raw)
    {
        if (raw is not Dictionary<string, object?> map)
        {
            return null;
        }

        var output = new Dictionary<string, bool>();
        foreach (var key in SafeAccountFlagKeys)
        {
            if (map.TryGetValue(key, out var value) && value is bool flag)
            {
                output[key] = flag;
            }
        }

        return output.Count == 0 ? null : output;
    }

    internal static Dictionary<string, object?>? SanitizeSubscriptionStatus(object? raw)
    {
        if (raw is not Dictionary<string, object?> map || map.Count == 0)
        {
            return null;
        }

        var output = new Dictionary<string, object?>();
        switch (map.GetValueOrDefault("status"))
        {
            case string text when !string.IsNullOrWhiteSpace(text):
                output["status"] = text;
                break;
            case int or long or double:
                output["status"] = map["status"]!;
                break;
        }

        foreach (var key in new[] { "isSubscribed", "isActive", "active", "subscribed", "isFamilySubscription", "isPurchaser" })
        {
            if (map.TryGetValue(key, out var value) && value is bool flag)
            {
                output[key] = flag;
            }
        }

        if (ParseEpochTime(map.GetValueOrDefault("expirationDate")) is { } expiry)
        {
            output["expirationDate"] = expiry.ToUnixTimeMilliseconds();
        }

        if (map.TryGetValue("music", out var musicValue) && musicValue is Dictionary<string, object?> musicBlock)
        {
            var cleanMusic = new Dictionary<string, object?>();
            foreach (var key in SafeMusicSubscriptionKeys)
            {
                if (!musicBlock.TryGetValue(key, out var val) || val is null)
                {
                    continue;
                }

                switch (val)
                {
                    case bool or int or long or ulong or double:
                        cleanMusic[key] = val;
                        break;
                    case string text when text.Length <= 64 && !text.Contains('@'):
                        cleanMusic[key] = text;
                        break;
                }
            }

            if (cleanMusic.Count > 0)
            {
                output["music"] = cleanMusic;
            }
        }

        if (map.TryGetValue("family", out var familyValue)
            && familyValue is Dictionary<string, object?> family
            && family.TryGetValue("hasFamily", out var hasFamily)
            && hasFamily is bool hasFamilyFlag)
        {
            output["family"] = new Dictionary<string, object?> { ["hasFamily"] = hasFamilyFlag };
        }

        if (map.TryGetValue("terms", out var termsValue) && termsValue is List<object?> terms)
        {
            var cleanTerms = new List<Dictionary<string, object?>>();
            foreach (var item in terms.Take(4))
            {
                if (item is not Dictionary<string, object?> termMap)
                {
                    continue;
                }

                var entry = new Dictionary<string, object?>();
                if (termMap.TryGetValue("type", out var typeValue) && typeValue is string typeText && typeText.Length <= 32)
                {
                    entry["type"] = typeText;
                }

                foreach (var numKey in new[] { "agreedToTerms", "latestTerms" })
                {
                    switch (termMap.GetValueOrDefault(numKey))
                    {
                        case int intValue:
                            entry[numKey] = intValue;
                            break;
                        case long longValue:
                            entry[numKey] = longValue;
                            break;
                        case double doubleValue when Math.Truncate(doubleValue) == doubleValue:
                            entry[numKey] = (long)doubleValue;
                            break;
                    }
                }

                if (entry.Count > 0)
                {
                    cleanTerms.Add(entry);
                }
            }

            if (cleanTerms.Count > 0)
            {
                output["terms"] = cleanTerms.Cast<object?>().ToList();
            }
        }

        return output.Count == 0 ? null : output;
    }

    internal static string CleanCode(object? value)
    {
        switch (value)
        {
            case null or bool:
                return string.Empty;
            case string text:
                return text.Trim();
            case int integer:
                return integer.ToString(CultureInfo.InvariantCulture);
            case long integer:
                return integer.ToString(CultureInfo.InvariantCulture);
            case ulong unsigned:
                return unsigned.ToString(CultureInfo.InvariantCulture);
            case double real:
                return Math.Truncate(real) == real
                    ? ((long)real).ToString(CultureInfo.InvariantCulture)
                    : real.ToString(CultureInfo.InvariantCulture).Trim();
            default:
                return (value.ToString() ?? string.Empty).Trim();
        }
    }

    internal static bool IsDeviceLimitDoc(Dictionary<string, object?>? doc)
    {
        if (doc is null)
        {
            return false;
        }

        foreach (var key in new[] { "failureType", "errorCode", "status" })
        {
            if (CleanCode(doc.GetValueOrDefault(key)) == "3058")
            {
                return true;
            }
        }

        return false;
    }

    internal static AppleSessionFailure? ClassifySessionFailure(int httpStatus, Dictionary<string, object?>? doc)
    {
        if (httpStatus is 401 or 403)
        {
            return new AppleSessionFailure(true, $"HTTP {httpStatus}", httpStatus, string.Empty, string.Empty);
        }

        if (doc is null)
        {
            return null;
        }

        var failure = CleanCode(doc.GetValueOrDefault("failureType"));
        var errorCode = CleanCode(doc.GetValueOrDefault("errorCode"));
        var docStatus = CleanCode(doc.GetValueOrDefault("status"));
        var codes = new[] { failure, errorCode, docStatus }.Where(c => c.Length > 0).ToArray();
        foreach (var code in codes)
        {
            if (NonExpiredServiceCodes.Contains(code))
            {
                return null;
            }
        }

        foreach (var code in codes)
        {
            if (SessionExpiredCodes.Contains(code))
            {
                return new AppleSessionFailure(
                    true,
                    $"store rejected session (failure={(failure.Length == 0 ? "-" : failure)}, errorCode={(errorCode.Length == 0 ? "-" : errorCode)})",
                    httpStatus,
                    failure,
                    errorCode);
            }
        }

        return null;
    }

    private static (bool Value, bool Exists) OptionalBoolField(Dictionary<string, object?>? map, string key)
    {
        if (map is not null && map.TryGetValue(key, out var value) && value is bool flag)
        {
            return (flag, true);
        }

        return (false, false);
    }

    internal static DateTimeOffset? ParseEpochTime(object? value)
    {
        double number;
        switch (value)
        {
            case null or bool:
                return null;
            case int integer:
                number = integer;
                break;
            case long integer:
                number = integer;
                break;
            case ulong unsigned:
                number = unsigned;
                break;
            case double real:
                number = real;
                break;
            case string text:
                if (!double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out number))
                {
                    return null;
                }

                break;
            default:
                return null;
        }

        if (number <= 0)
        {
            return null;
        }

        if (number > 1e11)
        {
            number /= 1000.0;
        }

        var seconds = (long)number;
        var nanoseconds = (long)((number - seconds) * 1e9);
        return DateTimeOffset.FromUnixTimeSeconds(seconds).AddTicks(nanoseconds / 100);
    }

    /// <summary>
    /// Interprets cached session fields or online subscription payloads.
    /// </summary>
    internal static AppleSubscriptionStatus EvaluateSubscriptionStatus(
        Dictionary<string, object?>? doc, DateTimeOffset now, string source)
    {
        var result = new AppleSubscriptionStatus { State = "unknown", Source = source };
        if (doc is null)
        {
            return result;
        }

        if (now == default)
        {
            now = DateTimeOffset.UtcNow;
        }

        if (doc.TryGetValue("accountFlags", out var flagsValue) && flagsValue is Dictionary<string, object?> flags)
        {
            (string Key, string Label)[] restricted =
            [
                ("isDisabledAccount", "account disabled"),
                ("isRestrictedAccount", "account restricted"),
                ("isInBadCredit", "account billing issue"),
                ("isInRestrictedRegion", "account in restricted region"),
            ];
            foreach (var (key, label) in restricted)
            {
                if (flags.TryGetValue(key, out var flagValue) && flagValue is bool flag && flag)
                {
                    result.Active = false;
                    result.State = "restricted";
                    result.RawStatus = "restricted";
                    result.Reason = label;
                    return result;
                }
            }
        }

        var sub = doc;
        if (doc.TryGetValue("subscriptionStatus", out var nestedValue) && nestedValue is Dictionary<string, object?> nested)
        {
            sub = nested;
        }

        var musicBlock = sub.TryGetValue("music", out var musicValue) ? musicValue as Dictionary<string, object?> : null;

        var (isFamily, _) = OptionalBoolField(musicBlock, "isFamilySubscription");
        if (!isFamily)
        {
            (isFamily, _) = OptionalBoolField(sub, "isFamilySubscription");
        }

        var (isPurchaser, hasPurchaser) = OptionalBoolField(musicBlock, "isPurchaser");
        if (!hasPurchaser)
        {
            (isPurchaser, hasPurchaser) = OptionalBoolField(sub, "isPurchaser");
        }

        if (isFamily)
        {
            result.IsFamily = true;
        }

        var trustActiveOverPastExpiry = source == SubscriptionStatusEndpoint
            || isFamily
            || (hasPurchaser && !isPurchaser);

        foreach (var map in new[] { musicBlock, sub })
        {
            if (map is not null && result.ExpiresAt is null)
            {
                var expiry = ParseEpochTime(map.GetValueOrDefault("expirationDate"));
                if (expiry is not null)
                {
                    result.ExpiresAt = expiry;
                }
            }
        }

        foreach (var map in new[] { musicBlock, sub })
        {
            if (map is null)
            {
                continue;
            }

            if (map.TryGetValue("status", out var statusValue)
                && statusValue is string rawStatus
                && !string.IsNullOrWhiteSpace(rawStatus))
            {
                var normalized = rawStatus.Trim().ToLowerInvariant();
                result.RawStatus = rawStatus;
                if (SubActiveStates.Contains(normalized))
                {
                    if (result.ExpiresAt is { } expiry && expiry <= now)
                    {
                        if (trustActiveOverPastExpiry)
                        {
                            result.ExpiresAt = null;
                        }
                        else
                        {
                            result.Active = false;
                            result.State = "expired";
                            result.Reason = "subscription expired";
                            return result;
                        }
                    }

                    result.Active = true;
                    result.State = "active";
                    return result;
                }

                if (SubExpiredStates.Contains(normalized))
                {
                    result.Active = false;
                    result.State = "expired";
                    result.Reason = "subscription " + normalized;
                    return result;
                }

                if (SubInactiveStates.Contains(normalized))
                {
                    result.Active = false;
                    result.State = "inactive";
                    result.Reason = "subscription " + normalized;
                    return result;
                }
            }

            foreach (var boolKey in new[] { "isActive", "isSubscribed", "active", "subscribed" })
            {
                if (map.TryGetValue(boolKey, out var boolValue) && boolValue is bool flag)
                {
                    if (flag)
                    {
                        if (result.ExpiresAt is { } expiry && expiry <= now)
                        {
                            if (trustActiveOverPastExpiry)
                            {
                                result.ExpiresAt = null;
                            }
                            else
                            {
                                result.Active = false;
                                result.State = "expired";
                                result.Reason = "subscription expired";
                                return result;
                            }
                        }

                        result.Active = true;
                        result.State = "active";
                        return result;
                    }

                    result.Active = false;
                    result.State = "inactive";
                    result.Reason = boolKey + "=false";
                    return result;
                }
            }
        }

        return result;
    }
}
