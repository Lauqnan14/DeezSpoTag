// Ported from amcore-hiro-go v1.2.0 fairplay/guid.go. SyngUp/amcore-hiro-go
// commit b7345e4325ddd281b621d4f9f2cde5058dc361b0. Modified 2026-12-12:
// translated from Go to C#. Upstream is licensed under the GNU AGPL v3; see
// LICENSE.amcore-hiro-go.txt in this directory.

using System.Security.Cryptography;
using System.Text;

namespace DeezSpoTag.Services.Download.Apple.FairPlay;

/// <summary>The six dot-separated segments of a 111-character FairPlay GUID.</summary>
public sealed record AppleFairPlayGuidSegments(string F1, string F2, string F3, string F4, string F5, string F6);

public static class AppleFairPlayGuid
{
    /// <summary>F2 segment used by BuildGuid when not overridden.</summary>
    public const string DefaultF2 = "00000000000000";

    /// <summary>F2 value observed on the verified upstream device/library.</summary>
    public const string ObservedF2 = "97cccc9966e22c";

    private const string ZeroSegment14 = "00000000000000";
    private static readonly int[] SegmentLengths = { 36, 14, 14, 14, 14, 14 };

    private static string NormalizeAndroidId(string androidId)
    {
        // Case is preserved because the ID is hashed verbatim downstream.
        if (androidId is null || androidId.Length != 16 || androidId.Any(c => !Uri.IsHexDigit(c)))
        {
            throw new ArgumentException(
                $"kotone: android_id must be exactly 16 hex characters, got \"{androidId}\"",
                nameof(androidId));
        }

        return androidId;
    }

    private static string F4(string androidId)
    {
        var aid = NormalizeAndroidId(androidId);
        var hex = Convert.ToHexString(SHA1.HashData(Encoding.ASCII.GetBytes(aid))).ToLowerInvariant();
        return hex[^14..];
    }

    private static string CheckSegment14(string value, string name)
    {
        if (value is null || value.Length != 14 || value.Any(c => c < 0x21 || c > 0x7e || c == '.'))
        {
            throw new ArgumentException(
                $"kotone: {name} must be exactly 14 printable ASCII characters other than '.', got \"{value}\"",
                nameof(value));
        }

        return value;
    }

    /// <summary>
    /// Builds the full 111-character GUID for android_id. When f2 or conf2 is
    /// empty, all-zero 14-character segments are used.
    /// </summary>
    public static string BuildGuid(string androidId, string? f2, string? conf2)
    {
        var aid = NormalizeAndroidId(androidId);
        var f2Norm = CheckSegment14(string.IsNullOrEmpty(f2) ? DefaultF2 : f2, "f2");
        var f3 = CheckSegment14(string.IsNullOrEmpty(conf2) ? ZeroSegment14 : conf2, "conf2");
        var f1Hex = Convert.ToHexString(AppleFairPlayGuidF1.GetF1(aid)).ToLowerInvariant();
        return string.Join(".", f1Hex, f2Norm, f3, F4(aid), ZeroSegment14, ZeroSegment14);
    }

    /// <summary>Splits a 111-character GUID into its six segments and validates lengths.</summary>
    public static AppleFairPlayGuidSegments ParseGuid(string guid)
    {
        var parts = guid?.Split('.') ?? [];
        if (parts.Length != 6)
        {
            throw new ArgumentException(
                $"kotone: a GUID has 6 dot-separated segments, got {parts.Length}", nameof(guid));
        }

        for (var i = 0; i < SegmentLengths.Length; i++)
        {
            if (parts[i].Length != SegmentLengths[i])
            {
                throw new ArgumentException(
                    $"kotone: GUID segment {i + 1} has length {parts[i].Length}, want {SegmentLengths[i]}",
                    nameof(guid));
            }
        }

        return new AppleFairPlayGuidSegments(parts[0], parts[1], parts[2], parts[3], parts[4], parts[5]);
    }

    /// <summary>Checks that the GUID's F1 and F4 segments match android_id.</summary>
    public static bool VerifyGuid(string guid, string androidId)
    {
        var aid = NormalizeAndroidId(androidId);
        var seg = ParseGuid(guid);
        var expectedF1 = Convert.ToHexString(AppleFairPlayGuidF1.GetF1(aid)).ToLowerInvariant();
        var expectedF4 = F4(aid);
        if (!string.Equals(seg.F1, expectedF1, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("kotone: GUID f1 mismatch");
        }

        if (!string.Equals(seg.F4, expectedF4, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("kotone: GUID f4 mismatch");
        }

        return true;
    }
}
