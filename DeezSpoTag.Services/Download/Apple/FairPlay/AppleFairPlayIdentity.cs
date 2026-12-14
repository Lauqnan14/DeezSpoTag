// Ported from amcore-hiro-go v1.2.0 fairplay/identity.go. SyngUp/amcore-hiro-go
// commit b7345e4325ddd281b621d4f9f2cde5058dc361b0. Modified 2026-12-12:
// translated from Go to C#. Upstream is licensed under the GNU AGPL v3; see
// LICENSE.amcore-hiro-go.txt in this directory.

using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace DeezSpoTag.Services.Download.Apple.FairPlay;

/// <summary>Derived or imported Android device identifiers.</summary>
public sealed record AppleFairPlayDeviceIdentity(string AndroidId, string Guid, string DeviceId, string Origin)
{
    /// <summary>Returns the 36-hex first segment of the GUID.</summary>
    public string GetF1Segment()
    {
        var idx = Guid.IndexOf('.');
        return idx < 0 ? Guid : Guid[..idx];
    }

    /// <summary>Returns the slash-separated AMP device-info string.</summary>
    public string GetDeviceInfo() => AppleFairPlayIdentity.DeviceInfoPrefix + "/" + AndroidId;

    /// <summary>Returns the 20-byte hardware hash derived from AndroidId.</summary>
    public byte[] GetHardwareHash() => AppleFairPlayIdentity.HardwareHashFromAndroidId(AndroidId);
}

/// <summary>One realistic Android handset profile used for deterministic per-device headers.</summary>
public sealed record AppleFairPlayAndroidDeviceModel(string Model, string OsVersion, string Build, string Dt);

public static class AppleFairPlayIdentity
{
    // FNV-1a 64 offset basis matching upstream verbatim (not the standard basis).
    private const ulong Fnv1a64OffsetBasis = 1469598103934665603UL;
    private const ulong Fnv1a64Prime = 1099511628211UL;

    /// <summary>Android Music device-info prefix.</summary>
    public const string DeviceInfoPrefix = "amp/5.0.2/Android/10/Pixel 8/7663314/en-US/en-US";

    private const string AndroidUaSalt = "hiro:ua-model:v1:";
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);
    private static readonly Regex AndroidUaDtRegex = new(
        @"^(Music/\S+\s+Android/.*)\(dt:(\d+)\)$",
        RegexOptions.Compiled,
        RegexTimeout);

    /// <summary>
    /// Rotating table of real Android handsets. All entries use Apple's AMS
    /// Android Music device type (dt:66); non-66 tokens are rejected upstream.
    /// </summary>
    public static IReadOnlyList<AppleFairPlayAndroidDeviceModel> AndroidDeviceModels { get; } =
    [
        new("Pixel 7", "13", "TQ3A.230805.001", "66"),
        new("Pixel 8", "14", "UQ1A.240205.004", "66"),
        new("Pixel 8 Pro", "14", "UQ1A.240205.004", "66"),
        new("SM-S918B", "14", "UP1A.231005.007", "66"),
        new("SM-G991B", "13", "TP1A.220624.014", "66"),
        new("22081212C", "13", "TP1A.220624.014", "66"),
        new("V2134A", "13", "TP1A.220624.014", "66"),
        new("SM-A536B", "14", "UP1A.231005.007", "66"),
        new("moto g84 5G", "14", "U1SMS34.102-13-6", "66"),
        new("CPH2451", "13", "TP1A.220905.001", "66"),
    ];

    private static string Sha1Hex(string input)
        => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();

    /// <summary>Derives a 16-char lowercase hex android_id from a username.</summary>
    public static string AndroidIdFromUsername(string username)
    {
        if (string.IsNullOrEmpty(username))
        {
            throw new ArgumentException("kotone: username must not be empty", nameof(username));
        }

        var hash = Fnv1a64OffsetBasis;
        unchecked
        {
            foreach (var b in Encoding.UTF8.GetBytes(username))
            {
                hash ^= b;
                hash *= Fnv1a64Prime;
            }
        }

        return hash.ToString("x16");
    }

    /// <summary>Derives the 12-char uppercase hex Android store GUID.</summary>
    public static string StoreGuidFromAndroidId(string androidId)
        => Sha1Hex("hiro:store-guid:v1:" + androidId)[..12].ToUpperInvariant();

    /// <summary>Derives the 36-char UUID-shaped store device ID.</summary>
    public static string DeviceIdFromAndroidId(string androidId)
    {
        var hx = Sha1Hex("hiro:device-id:v1:" + androidId)[..32];
        return $"{hx[0..8]}-{hx[8..12]}-{hx[12..16]}-{hx[16..20]}-{hx[20..32]}";
    }

    /// <summary>
    /// Rewrites legacy persisted Android Music user agents carrying a non-66
    /// dt token back to (dt:66).
    /// </summary>
    public static string NormalizeAndroidUserAgent(string userAgent)
    {
        var trimmed = userAgent?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            return userAgent;
        }

        var match = AndroidUaDtRegex.Match(trimmed);
        if (!match.Success || match.Groups[2].Value == "66")
        {
            return trimmed;
        }

        return match.Groups[1].Value + "(dt:66)";
    }

    /// <summary>Deterministically selects an Android handset profile for androidId.</summary>
    public static AppleFairPlayAndroidDeviceModel AndroidDeviceModelFor(string androidId)
    {
        var sum = SHA1.HashData(Encoding.UTF8.GetBytes(AndroidUaSalt + androidId));
        var models = AndroidDeviceModels;
        var mod = 0;
        foreach (var b in sum)
        {
            mod = (mod * 256 + b) % models.Count;
        }

        return models[mod];
    }

    /// <summary>Builds the per-device AMS Store User-Agent for androidId.</summary>
    public static string AndroidUserAgent(string androidId)
    {
        var m = AndroidDeviceModelFor(androidId);
        return $"Music/6.0 Android/{m.OsVersion} model/{m.Model} build/{m.Build} (dt:{m.Dt})";
    }

    /// <summary>Builds the per-device AuthKit X-MMe-Client-Info string for androidId.</summary>
    public static string AndroidClientInfo(string androidId)
    {
        var m = AndroidDeviceModelFor(androidId);
        return $"<{m.Model}> <Android;{m.OsVersion};{m.Build}> <com.apple.AuthKit/1 (com.apple.android.music/6.0)>";
    }

    /// <summary>Derives the deterministic per-device 14-char lowercase hex F2 GUID segment.</summary>
    public static string F2FromAndroidId(string androidId)
    {
        if (string.IsNullOrEmpty(androidId))
        {
            throw new ArgumentException("kotone: android_id must not be empty", nameof(androidId));
        }

        return Sha1Hex("hiro:guid-f2:v1:" + androidId)[..14];
    }

    /// <summary>Extracts the 14-character F2 segment from a valid 111-character GUID.</summary>
    public static bool TryGetGuidF2(string guid, out string f2)
    {
        f2 = string.Empty;
        if (guid is null || guid.Length != 111 || guid.Count(c => c == '.') != 5)
        {
            return false;
        }

        var parts = guid.Split('.');
        if (parts.Length != 6 || parts[1].Length != 14)
        {
            return false;
        }

        f2 = parts[1];
        return true;
    }

    /// <summary>Derives the 20-byte SHA-1 hardware hash for android_id.</summary>
    public static byte[] HardwareHashFromAndroidId(string androidId)
    {
        if (string.IsNullOrEmpty(androidId))
        {
            throw new ArgumentException("kotone: android_id must not be empty", nameof(androidId));
        }

        return SHA1.HashData(Encoding.UTF8.GetBytes("hiro:hardware:v1:" + androidId));
    }

    /// <summary>
    /// Builds a device identity from a 16-char lowercase hex android_id.
    /// </summary>
    public static AppleFairPlayDeviceIdentity BuildIdentity(string androidId, string? f2, string? origin)
    {
        var aid = androidId?.Trim() ?? string.Empty;
        if (aid.Length != 16 || aid.Any(c => !((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))))
        {
            throw new ArgumentException(
                $"kotone: android_id must be 16 lowercase hex chars, got \"{androidId}\"",
                nameof(androidId));
        }

        if (string.IsNullOrEmpty(f2))
        {
            f2 = AppleFairPlayGuid.DefaultF2;
        }

        if (string.IsNullOrEmpty(origin))
        {
            origin = "derived";
        }

        var guid = AppleFairPlayGuid.BuildGuid(aid, f2, "");
        if (guid.Length != 111)
        {
            throw new InvalidOperationException($"kotone: unexpected GUID length {guid.Length}");
        }

        return new AppleFairPlayDeviceIdentity(aid, guid, DeviceIdFromAndroidId(aid), origin);
    }

    /// <summary>
    /// Derives a full device identity from an Apple ID username, generating a
    /// deterministic per-device non-zero F2 segment from android_id.
    /// </summary>
    public static AppleFairPlayDeviceIdentity IdentityFromUsername(string username)
        => IdentityFromUsernameWithF2(username, "");

    /// <summary>
    /// Derives a full device identity from a username, using the supplied f2
    /// when non-empty (to preserve an existing device's F2) or deriving a
    /// deterministic per-device F2 otherwise.
    /// </summary>
    public static AppleFairPlayDeviceIdentity IdentityFromUsernameWithF2(string username, string? f2)
    {
        var aid = AndroidIdFromUsername(username);
        if (string.IsNullOrEmpty(f2))
        {
            f2 = F2FromAndroidId(aid);
        }

        return BuildIdentity(aid, f2, "username");
    }
}
