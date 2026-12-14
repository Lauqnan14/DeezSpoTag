// Ported from amcore-hiro-go v1.2.0 fairplay/tllv.go.
// SyngUp/amcore-hiro-go commit b7345e4325ddd281b621d4f9f2cde5058dc361b0.
// Modified 2026-12-12: translated from Go to C#. Upstream is licensed under
// the GNU AGPL v3; see LICENSE.amcore-hiro-go.txt in this directory.

using System.Buffers.Binary;
using System.Text;

namespace DeezSpoTag.Services.Download.Apple.FairPlay;

/// <summary>One parsed TLLV entry from a plaintext SPC stream.</summary>
internal sealed record AppleFairPlayTllvBlock(
    int Index,
    int Offset,
    ulong Tag,
    string Name,
    bool IsSemantic,
    int Total,
    int VLen,
    byte[] Value,
    byte[] Pad);

internal sealed class AppleFairPlayTllvStreamParams
{
    internal required string KeyUri { get; init; }
    internal ulong AdamId { get; init; }
    internal ulong MovieId { get; init; }
    internal uint Now { get; init; }
    internal Func<int, byte[]>? RandomFill { get; init; }
    internal AppleFairPlayStreamLayout? Layout { get; init; }
    internal byte[]? ExtDeviceAuthBody { get; init; }
    internal byte[]? SessionKeyR1Integrity { get; init; }
    internal byte[]? SessionKeyR1 { get; init; }
    internal byte[]? R2 { get; init; }
    internal uint PlaybackState { get; init; }
}

internal static class AppleFairPlayTllv
{
    // Semantic SPC v2 TLLV tags in exact emission order.
    internal const ulong TagSecurityLevelReport = 0xB18EE16EA50F6C02;
    internal const ulong TagAntiReplaySeed = 0x89C90F12204106B2;
    internal const ulong TagAssetId = 0x1BF7F53F5D5D5A1F;
    internal const ulong TagTransactionId = 0x47AA7AD3440577DE;
    internal const ulong TagProtocolVersionUsed = 0x5D81BCBCC7F61703;
    internal const ulong TagProtocolVersionsSupported = 0x67B8FB79ECCE1A13;
    internal const ulong TagExtClientVersion = 0x90AC153DACFF0416;
    internal const ulong TagExtDeviceAuthBlock = 0x82C2A59E989CD817;
    internal const ulong TagReturnRequest = 0x19F9D4E5AB7609CB;
    internal const ulong TagStreamingIndicator = 0xABB0256A31843974;
    internal const ulong TagExtBuildCapability = 0xA8F47E43AF7E84E8;
    internal const ulong TagMediaPlaybackState = 0xEB8EFDF2B25AB3A0;
    internal const ulong TagExtSessionNonce = 0xC392EC5891EFA7D0;
    internal const ulong TagOfflineSync = 0x77966DE1DC1083AD;
    internal const ulong TagClientCapabilities = 0x9C02AF3253C07FB2;
    internal const ulong TagDeviceInfo = 0xD43FC6ABC596AAE7;
    internal const ulong TagSessionKeyR1Integrity = 0xB349D4809E910687;
    internal const ulong TagSessionKeyR1 = 0x3D1A10B8BFFAC2EC;
    internal const ulong TagR2 = 0x71B5595AC1521133;

    internal const uint PlaybackStateReadyToStart = 0xF4DEE5A2;
    internal const uint PlaybackStateUnregistered = 0x5991BF20;

    internal static readonly ulong[] AllSemanticTags =
    [
        TagSecurityLevelReport,
        TagAntiReplaySeed,
        TagAssetId,
        TagTransactionId,
        TagProtocolVersionUsed,
        TagProtocolVersionsSupported,
        TagExtClientVersion,
        TagExtDeviceAuthBlock,
        TagReturnRequest,
        TagStreamingIndicator,
        TagExtBuildCapability,
        TagMediaPlaybackState,
        TagExtSessionNonce,
        TagOfflineSync,
        TagClientCapabilities,
        TagDeviceInfo,
        TagSessionKeyR1Integrity,
        TagSessionKeyR1,
        TagR2,
    ];

    private static readonly Dictionary<ulong, string> KnownTagSet = new()
    {
        [TagSecurityLevelReport] = "SecurityLevelReport",
        [TagAntiReplaySeed] = "AntiReplaySeed",
        [TagAssetId] = "AssetID",
        [TagTransactionId] = "TransactionID",
        [TagProtocolVersionUsed] = "ProtocolVersionUsed",
        [TagProtocolVersionsSupported] = "ProtocolVersionsSupported",
        [TagExtClientVersion] = "ExtClientVersion",
        [TagExtDeviceAuthBlock] = "ExtDeviceAuthBlock",
        [TagReturnRequest] = "ReturnRequest",
        [TagStreamingIndicator] = "StreamingIndicator",
        [TagExtBuildCapability] = "ExtBuildCapability",
        [TagMediaPlaybackState] = "MediaPlaybackState",
        [TagExtSessionNonce] = "ExtSessionNonce",
        [TagOfflineSync] = "OfflineSync",
        [TagClientCapabilities] = "ClientCapabilities",
        [TagDeviceInfo] = "DeviceInfo",
        [TagSessionKeyR1Integrity] = "SessionKeyR1Integrity",
        [TagSessionKeyR1] = "SessionKeyR1",
        [TagR2] = "R2",
    };

    private static byte[] Be64Bytes(ulong value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, value);
        return bytes;
    }

    private static readonly byte[] ConstSecurityLevelReport =
    [
        0, 0, 0, 1, 0, 0, 0, 0, 0x32, 0xF0, 0x00, 0x49, 0x66, 0xA5, 0xC4, 0xF8, 0, 0, 0, 0,
    ];
    private static readonly byte[] ConstProtocolVersionUsed = [0, 0, 0, 1];
    private static readonly byte[] ConstProtocolVersionsSupported = [0, 0, 0, 1];
    private static readonly byte[] ConstExtClientVersion = [.. Be64Bytes(1), .. Be64Bytes(10)];
    private static readonly byte[] ConstExtDeviceAuthHeader = [0, 0, 0, 2, 0, 0, 0, 0x50];
    private static readonly byte[] ConstReturnRequestFixed =
        [.. Be64Bytes(TagAssetId), .. Be64Bytes(TagTransactionId), .. Be64Bytes(TagExtSessionNonce)];
    private static readonly byte[] ConstExtBuildCapability = Be64Bytes(0x000000018A447B20);
    private static readonly byte[] ConstOfflineSyncVersion = [0, 0, 0, 0];
    private static readonly byte[] ConstClientCapabilities = [.. Be64Bytes(0), .. Be64Bytes(0x5F)];
    private static readonly byte[] ConstDeviceInfo = [.. Be64Bytes(0x61F568A4799CEF9B), .. Be64Bytes(1)];

    private static byte[] Fill(Func<int, byte[]>? fill, int count)
        => AppleFairPlayFields.FillRandom(fill, count);

    internal static int Align16Min(int valueLength)
        => valueLength == 0 ? 16 : (valueLength + 15) & ~15;

    private static uint RandU32(Func<int, byte[]>? fill)
        => BinaryPrimitives.ReadUInt32BigEndian(Fill(fill, 4));

    private static ulong RandU64(Func<int, byte[]>? fill)
        => BinaryPrimitives.ReadUInt64BigEndian(Fill(fill, 8));

    private static int RandIntRange(Func<int, byte[]>? fill, int lo, int hi)
    {
        var span = hi - lo + 1;
        if (span <= 1)
        {
            return lo;
        }

        return lo + (int)(RandU32(fill) % (uint)span);
    }

    private static ulong RandDecoyTag(Func<int, byte[]>? fill, HashSet<ulong> used)
    {
        for (var attempt = 0; attempt < 16; attempt++)
        {
            var tag = RandU64(fill);
            if (attempt > 0)
            {
                unchecked
                {
                    tag ^= (ulong)attempt * 0x9E3779B97F4A7C15UL;
                }
            }

            if (tag == 0 || KnownTagSet.ContainsKey(tag) || used.Contains(tag))
            {
                continue;
            }

            used.Add(tag);
            return tag;
        }

        var fallback = 0x5A5A5A5A5A5A5A5AUL ^ (ulong)used.Count;
        while (fallback == 0 || KnownTagSet.ContainsKey(fallback) || used.Contains(fallback))
        {
            fallback++;
        }

        used.Add(fallback);
        return fallback;
    }

    private static byte[] PackTllv(ulong tag, byte[] value, int total, Func<int, byte[]>? fill)
    {
        var vlen = value.Length;
        if (total % 16 != 0)
        {
            throw new ArgumentException($"kotone: TLLV 0x{tag:x16} total={total} not multiple of 16");
        }

        if (total < vlen)
        {
            throw new ArgumentException($"kotone: TLLV 0x{tag:x16} total={total} < vlen={vlen}");
        }

        var output = new byte[16 + total];
        BinaryPrimitives.WriteUInt64BigEndian(output.AsSpan(0, 8), tag);
        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(8, 4), (uint)total);
        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(12, 4), (uint)vlen);
        value.AsSpan().CopyTo(output.AsSpan(16, vlen));
        if (total > vlen)
        {
            Fill(fill, total - vlen).AsSpan().CopyTo(output.AsSpan(16 + vlen));
        }

        return output;
    }

    internal static byte[] BuildTllvStream(AppleFairPlayTllvStreamParams parameters)
    {
        var fill = parameters.RandomFill;
        var layout = parameters.Layout ?? AppleFairPlayFields.SampleDefaultLayout(parameters.KeyUri.Length, fill);
        var rrDecoyCount = layout.ReturnRequestDecoyCount <= 0 ? 5 : layout.ReturnRequestDecoyCount;
        var playbackState = parameters.PlaybackState == 0
            ? PlaybackStateReadyToStart
            : parameters.PlaybackState;

        var usedTags = new HashSet<ulong>(AllSemanticTags);
        const int rrPos = 8;
        var renderedGaps = new byte[AllSemanticTags.Length][];
        var decoyTagsBeforeRr = new List<ulong>();

        for (var i = 0; i < AllSemanticTags.Length; i++)
        {
            if (i >= layout.GapsBefore.Length)
            {
                continue;
            }

            using var buffer = new MemoryStream();
            foreach (var spec in layout.GapsBefore[i])
            {
                var dtag = spec.Tag;
                if (dtag == 0)
                {
                    dtag = RandDecoyTag(fill, usedTags);
                }
                else
                {
                    usedTags.Add(dtag);
                }

                if (i <= rrPos)
                {
                    decoyTagsBeforeRr.Add(dtag);
                }

                var dval = spec.VLen > 0 ? Fill(fill, spec.VLen) : [];
                var block = PackTllv(dtag, dval, spec.Total, fill);
                buffer.Write(block);
            }

            renderedGaps[i] = buffer.ToArray();
        }

        var rrDecoys = new List<ulong>();
        var pool = new List<ulong>(decoyTagsBeforeRr);
        while (rrDecoys.Count < rrDecoyCount && pool.Count > 0)
        {
            var pick = RandIntRange(fill, 0, pool.Count - 1);
            rrDecoys.Add(pool[pick]);
            pool.RemoveAt(pick);
        }

        while (rrDecoys.Count < rrDecoyCount)
        {
            rrDecoys.Add(RandDecoyTag(fill, usedTags));
        }

        var ext80 = parameters.ExtDeviceAuthBody ?? Fill(fill, 80);
        if (ext80.Length != 80)
        {
            throw new ArgumentException(
                $"kotone: ext_device_auth_body must be 80 bytes, got {ext80.Length}");
        }

        var r1Int = parameters.SessionKeyR1Integrity ?? Fill(fill, 16);
        if (r1Int.Length != 16)
        {
            throw new ArgumentException(
                $"kotone: session_key_r1_integrity must be 16 bytes, got {r1Int.Length}");
        }

        var r1Val = parameters.SessionKeyR1 ?? Fill(fill, 112);
        if (r1Val.Length != 112)
        {
            throw new ArgumentException($"kotone: session_key_r1 must be 112 bytes, got {r1Val.Length}");
        }

        var r2Val = parameters.R2 ?? Fill(fill, 21);
        if (r2Val.Length != 21)
        {
            throw new ArgumentException($"kotone: r2 must be 21 bytes, got {r2Val.Length}");
        }

        var antiReplay = Fill(fill, 16);
        var txId = Fill(fill, 8);
        var streamInd = Fill(fill, 8);
        var extNonce = Fill(fill, 8);
        var offlineRand = Fill(fill, 36);

        var extAuthBlock = new byte[88];
        ConstExtDeviceAuthHeader.AsSpan().CopyTo(extAuthBlock);
        ext80.AsSpan().CopyTo(extAuthBlock.AsSpan(8));

        var rrVal = new byte[24 + rrDecoys.Count * 8];
        ConstReturnRequestFixed.AsSpan().CopyTo(rrVal);
        for (var i = 0; i < rrDecoys.Count; i++)
        {
            BinaryPrimitives.WriteUInt64BigEndian(rrVal.AsSpan(24 + i * 8, 8), rrDecoys[i]);
        }

        var mediaPlayback = new byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(mediaPlayback.AsSpan(0, 4), parameters.Now);
        BinaryPrimitives.WriteUInt32BigEndian(mediaPlayback.AsSpan(4, 4), playbackState);
        BinaryPrimitives.WriteUInt64BigEndian(mediaPlayback.AsSpan(8, 8), parameters.MovieId);

        var offlineSync = new byte[40];
        ConstOfflineSyncVersion.AsSpan().CopyTo(offlineSync);
        offlineRand.AsSpan().CopyTo(offlineSync.AsSpan(4));

        var semValues = new Dictionary<ulong, byte[]>
        {
            [TagSecurityLevelReport] = ConstSecurityLevelReport,
            [TagAntiReplaySeed] = antiReplay,
            [TagAssetId] = Encoding.UTF8.GetBytes(parameters.KeyUri),
            [TagTransactionId] = txId,
            [TagProtocolVersionUsed] = ConstProtocolVersionUsed,
            [TagProtocolVersionsSupported] = ConstProtocolVersionsSupported,
            [TagExtClientVersion] = ConstExtClientVersion,
            [TagExtDeviceAuthBlock] = extAuthBlock,
            [TagReturnRequest] = rrVal,
            [TagStreamingIndicator] = streamInd,
            [TagExtBuildCapability] = ConstExtBuildCapability,
            [TagMediaPlaybackState] = mediaPlayback,
            [TagExtSessionNonce] = extNonce,
            [TagOfflineSync] = offlineSync,
            [TagClientCapabilities] = ConstClientCapabilities,
            [TagDeviceInfo] = ConstDeviceInfo,
            [TagSessionKeyR1Integrity] = r1Int,
            [TagSessionKeyR1] = r1Val,
            [TagR2] = r2Val,
        };

        using var output = new MemoryStream();
        for (var i = 0; i < AllSemanticTags.Length; i++)
        {
            var gap = renderedGaps[i];
            if (gap is { Length: > 0 })
            {
                output.Write(gap);
            }

            var tag = AllSemanticTags[i];
            var val = semValues[tag];
            if (!layout.SemanticTotals.TryGetValue(tag, out var total))
            {
                var extra = RandIntRange(fill, 0, 10);
                total = Align16Min(val.Length) + extra * 16;
            }

            output.Write(PackTllv(tag, val, total, fill));
        }

        foreach (var spec in layout.TailGap)
        {
            var dtag = spec.Tag;
            if (dtag == 0)
            {
                dtag = RandDecoyTag(fill, usedTags);
            }
            else
            {
                usedTags.Add(dtag);
            }

            var dval = spec.VLen > 0 ? Fill(fill, spec.VLen) : [];
            output.Write(PackTllv(dtag, dval, spec.Total, fill));
        }

        return output.ToArray();
    }

    internal static List<AppleFairPlayTllvBlock> ParseTllvStream(byte[] data)
    {
        var blocks = new List<AppleFairPlayTllvBlock>();
        var off = 0;
        var idx = 0;
        while (off < data.Length)
        {
            if (off + 16 > data.Length)
            {
                throw new ArgumentException($"kotone: truncated TLLV header at offset {off}");
            }

            var tag = BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(off, 8));
            var total = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(off + 8, 4));
            var vlen = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(off + 12, 4));
            if (total % 16 != 0 || total < vlen || off + 16 + total > data.Length)
            {
                throw new ArgumentException(
                    $"kotone: invalid TLLV at offset {off}: tag=0x{tag:x16} total={total} vlen={vlen} len={data.Length}");
            }

            var isSemantic = KnownTagSet.TryGetValue(tag, out var name);
            if (!isSemantic)
            {
                name = "PaddingDecoy";
            }

            blocks.Add(new AppleFairPlayTllvBlock(
                idx,
                off,
                tag,
                name,
                isSemantic,
                total,
                vlen,
                data.AsSpan(off + 16, vlen).ToArray(),
                data.AsSpan(off + 16 + vlen, total - vlen).ToArray()));
            off += 16 + total;
            idx++;
        }

        return blocks;
    }
}
