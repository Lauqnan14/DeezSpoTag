// Ported from amcore-hiro-go v1.2.0 fairplay/dispatch.go.
// SyngUp/amcore-hiro-go commit b7345e4325ddd281b621d4f9f2cde5058dc361b0.
// Modified 2026-12-12: translated from Go to C#. Upstream is licensed under
// the GNU AGPL v3; see LICENSE.amcore-hiro-go.txt in this directory.

using System.Globalization;

namespace DeezSpoTag.Services.Download.Apple.FairPlay;

/// <summary>Structured subPlaybackDispatch refusal fields and recovery guidance.</summary>
public sealed record AppleFairPlayDispatchDiagnostics(
    string FailureType,
    string ErrorCode,
    string Status,
    bool? MAllowed,
    string CustomerMessage,
    string DialogMessage,
    string Hint);

public static class AppleFairPlayDispatch
{
    private static readonly Dictionary<string, string> ServiceHints = new()
    {
        ["AMD-Action:subPlaybackDispatch:SM"] =
            "AMD device/OTP verification rejected on subPlaybackDispatch — check system clock synchronization (or stale CDN clock skew), verify the store profile, or re-authenticate.",
        ["5113"] =
            "FairPlay subscription keybag/sbsync refresh refused — verify the store profile User-Agent carries (dt:66) and that the account has an active subscription, then re-authenticate.",
        ["3076"] =
            "Track is currently unavailable for this account or storefront — verify storefront availability for this track.",
        ["3077"] =
            "Playback asset unavailable for this account or storefront — verify storefront availability for this track.",
        ["3046"] =
            "Item playback not permitted in the current storefront or region — verify that your account storefront matches the track region.",
        ["3006"] =
            "Account authorization refused for playback — refresh account credentials and verify subscription eligibility.",
    };

    /// <summary>Builds the XML plist body for subPlaybackDispatch.</summary>
    public static byte[] BuildDispatchBody(string guid, string adamId, byte[]? sbsyncPacket, byte[]? kbsyncPacket)
    {
        var doc = new Dictionary<string, object?>
        {
            ["guid"] = guid,
            ["salableAdamId"] = adamId,
            ["productType"] = "S",
            ["pricingParameters"] = "SUBS",
            ["price"] = "0",
        };
        if (kbsyncPacket is { Length: > 0 })
        {
            doc["kbsync"] = kbsyncPacket;
        }

        if (sbsyncPacket is { Length: > 0 })
        {
            doc["sbsync"] = Convert.ToBase64String(sbsyncPacket);
        }

        return AppleFairPlayPlist.MarshalXml(doc);
    }

    /// <summary>Extracts the master HLS playlist URL from a decoded dispatch plist dictionary.</summary>
    public static string DispatchPlaylistUrl(Dictionary<string, object?>? doc)
    {
        var item = FirstSongItem(doc)
            ?? throw new InvalidOperationException("subPlaybackDispatch returned no items");
        foreach (var key in new[] { "mp-hls-playlist-url", "hls-playlist-url" })
        {
            if (item.TryGetValue(key, out var value) && value is string text && text.Length > 0)
            {
                return text;
            }
        }

        if (item.TryGetValue("assets", out var assetsValue) && assetsValue is List<object?> assets)
        {
            foreach (var asset in assets)
            {
                if (asset is Dictionary<string, object?> map
                    && map.TryGetValue("URL", out var urlValue)
                    && urlValue is string url
                    && url.Length > 0)
                {
                    return url;
                }
            }
        }

        throw new InvalidOperationException("subPlaybackDispatch returned no playlist URL");
    }

    /// <summary>Extracts an optional inline base64 CKC blob from a decoded dispatch dictionary.</summary>
    public static byte[]? DispatchCkc(Dictionary<string, object?>? doc)
    {
        var item = FirstSongItem(doc);
        if (item is null
            || !item.TryGetValue("ckc", out var value)
            || value is not string encoded
            || encoded.Length == 0)
        {
            return null;
        }

        return Convert.FromBase64String(encoded);
    }

    private static Dictionary<string, object?>? FirstSongItem(Dictionary<string, object?>? doc)
    {
        if (doc is null
            || !doc.TryGetValue("songList", out var value)
            || value is not List<object?> list
            || list.Count == 0)
        {
            return null;
        }

        return list[0] as Dictionary<string, object?>;
    }

    private static string CleanDocStr(object? value)
    {
        if (value is null or bool)
        {
            return string.Empty;
        }

        return value switch
        {
            string text => text.Trim(),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture).Trim(),
            _ => (value.ToString() ?? string.Empty).Trim(),
        };
    }

    private static string ExtractDialogMessage(Dictionary<string, object?> doc)
    {
        if (!doc.TryGetValue("dialog", out var value) || value is not Dictionary<string, object?> dialog)
        {
            return string.Empty;
        }

        var parts = new List<string>();
        foreach (var key in new[] { "message", "explanation" })
        {
            var text = dialog.TryGetValue(key, out var dialogValue) ? CleanDocStr(dialogValue) : string.Empty;
            if (text.Length > 0 && !parts.Contains(text))
            {
                parts.Add(text);
            }
        }

        return string.Join(" — ", parts);
    }

    private static string LookupDispatchHint(params string[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (candidate.Length > 0 && ServiceHints.TryGetValue(candidate, out var hint))
            {
                return hint;
            }
        }

        return string.Empty;
    }

    /// <summary>
    /// Reports whether the document is a transient AMD clock refusal
    /// (m-allowed=false, no songList, empty failureType) that typically
    /// recovers on an immediate retry.
    /// </summary>
    public static bool IsAmdClockRetryable(Dictionary<string, object?>? doc)
    {
        if (doc is null || FirstSongItem(doc) is not null)
        {
            return false;
        }

        if (!doc.TryGetValue("m-allowed", out var allowedValue) || allowedValue is not bool mAllowed || mAllowed)
        {
            return false;
        }

        if (CleanDocStr(doc.GetValueOrDefault("failureType")).Length > 0)
        {
            return false;
        }

        return CleanDocStr(doc.GetValueOrDefault("customerMessage"))
            .StartsWith("AMD-Action:subPlaybackDispatch", StringComparison.Ordinal);
    }

    /// <summary>Extracts structured refusal fields and recovery hints from a failed dispatch document.</summary>
    public static AppleFairPlayDispatchDiagnostics? DiagnoseDispatchDocument(Dictionary<string, object?>? doc)
    {
        if (doc is null)
        {
            return null;
        }

        var failureType = CleanDocStr(doc.GetValueOrDefault("failureType"));
        var errorCode = CleanDocStr(doc.GetValueOrDefault("errorCode"));
        var status = CleanDocStr(doc.GetValueOrDefault("status"));
        var hasNonZeroError = errorCode.Length > 0 && errorCode != "0";
        var hasNonZeroStatus = status.Length > 0 && status != "0";
        var mAllowedFalse = doc.TryGetValue("m-allowed", out var allowedValue)
            && allowedValue is bool allowedFalse
            && !allowedFalse;
        var customerMessage = CleanDocStr(doc.GetValueOrDefault("customerMessage"));
        var dialogMessage = ExtractDialogMessage(doc);
        var hint = LookupDispatchHint(errorCode, failureType, status, customerMessage);

        if (failureType.Length == 0
            && !hasNonZeroError
            && !hasNonZeroStatus
            && !mAllowedFalse
            && customerMessage.Length == 0
            && dialogMessage.Length == 0
            && hint.Length == 0)
        {
            return null;
        }

        return new AppleFairPlayDispatchDiagnostics(
            failureType,
            hasNonZeroError ? errorCode : string.Empty,
            hasNonZeroStatus ? status : string.Empty,
            mAllowedFalse ? false : null,
            customerMessage,
            dialogMessage,
            hint);
    }

    /// <summary>
    /// Formats a user-facing error message for a failed dispatch response,
    /// including structured refusal fields and recovery hints when available.
    /// </summary>
    public static string FormatDispatchFailure(Dictionary<string, object?>? doc, string defaultMessage)
    {
        if (string.IsNullOrEmpty(defaultMessage))
        {
            defaultMessage = "subPlaybackDispatch returned no playlist URL";
        }

        var diag = DiagnoseDispatchDocument(doc);
        if (diag is null)
        {
            return defaultMessage;
        }

        var parts = new List<string>();
        if (diag.FailureType.Length > 0)
        {
            parts.Add("failureType=" + diag.FailureType);
        }

        if (diag.ErrorCode.Length > 0)
        {
            parts.Add("errorCode=" + diag.ErrorCode);
        }

        if (diag.Status.Length > 0)
        {
            parts.Add("status=" + diag.Status);
        }

        if (diag.MAllowed is false)
        {
            parts.Add("m-allowed=false");
        }

        if (diag.CustomerMessage.Length > 0)
        {
            parts.Add("customerMessage=" + diag.CustomerMessage);
        }

        if (diag.DialogMessage.Length > 0)
        {
            parts.Add("dialog=" + diag.DialogMessage);
        }

        var message = parts.Count > 0
            ? $"subPlaybackDispatch rejected ({string.Join(", ", parts)})"
            : defaultMessage;
        return diag.Hint.Length > 0 ? message + " — " + diag.Hint : message;
    }
}
