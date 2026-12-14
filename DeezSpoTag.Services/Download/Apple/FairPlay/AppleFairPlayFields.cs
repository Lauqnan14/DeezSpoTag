// Ported from amcore-hiro-go v1.2.0 fairplay/fields.go.
// SyngUp/amcore-hiro-go commit b7345e4325ddd281b621d4f9f2cde5058dc361b0.
// Modified 2026-12-12: translated from Go to C#. Upstream is licensed under
// the GNU AGPL v3; see LICENSE.amcore-hiro-go.txt in this directory.

using System.Buffers.Binary;

namespace DeezSpoTag.Services.Download.Apple.FairPlay;

/// <summary>Geometry of one padding/decoy TLLV block. Tag 0 means random.</summary>
internal sealed record AppleFairPlayPaddingBlockSpec(int Total, int VLen, ulong Tag = 0);

/// <summary>Controls block total lengths and inter-semantic padding blocks.</summary>
internal sealed class AppleFairPlayStreamLayout
{
    internal required Dictionary<ulong, int> SemanticTotals { get; init; }
    internal required List<AppleFairPlayPaddingBlockSpec>[] GapsBefore { get; init; }
    internal required List<AppleFairPlayPaddingBlockSpec> TailGap { get; init; }
    internal required int ReturnRequestDecoyCount { get; init; }
}

internal static class AppleFairPlayFields
{
    private static readonly byte[] ExtAuthKey =
    [
        0xf7, 0x15, 0xc8, 0xfe, 0xbb, 0x21, 0x24, 0x3c, 0x64, 0xc4, 0x56, 0x13, 0xcf, 0x92, 0x42, 0xd5,
    ];

    private static readonly byte[] ExtAuthIv =
    [
        0x3a, 0x27, 0xb2, 0x0f, 0xcb, 0x62, 0x67, 0x5a, 0xf4, 0x9a, 0x43, 0xa8, 0x79, 0x17, 0x8f, 0x67,
    ];

    private static readonly byte[] ExtAuthConst8 = [0x0a, 0x0e, 0x00, 0x00, 0x00, 0x00, 0x00, 0x06];

    internal static byte[] FillRandom(Func<int, byte[]>? fill, int count)
        => (fill ?? AppleFairPlayCrypto.FillRandom)(count);

    internal static byte RandByte(Func<int, byte[]>? fill)
    {
        var bytes = FillRandom(fill, 1);
        return bytes.Length > 0 ? bytes[0] : (byte)0;
    }

    /// <summary>Builds the 80-byte encrypted ExtDeviceAuthBlock body.</summary>
    internal static byte[] BuildExtDeviceAuthBody(
        byte[] certDer, byte[]? nonce16, byte[]? tail32, Func<int, byte[]>? fill = null)
    {
        var leaf = AppleFairPlaySpcContainer.SelectLeafCert(certDer);
        using (leaf.Certificate)
        {
            nonce16 ??= FillRandom(fill, 16);
            tail32 ??= FillRandom(fill, 32);
            if (nonce16.Length != 16)
            {
                throw new ArgumentException($"kotone: nonce16 must be 16 bytes, got {nonce16.Length}", nameof(nonce16));
            }

            if (tail32.Length != 32)
            {
                throw new ArgumentException($"kotone: tail32 must be 32 bytes, got {tail32.Length}", nameof(tail32));
            }

            var pt80 = new byte[80];
            nonce16.AsSpan().CopyTo(pt80);
            ExtAuthConst8.AsSpan().CopyTo(pt80.AsSpan(16, 8));
            leaf.Sha1.AsSpan().CopyTo(pt80.AsSpan(24, 20));
            BinaryPrimitives.WriteUInt32BigEndian(pt80.AsSpan(44, 4), 32);
            tail32.AsSpan().CopyTo(pt80.AsSpan(48, 32));
            return AppleFairPlayCrypto.AesCbcEncrypt(ExtAuthKey, ExtAuthIv, pt80);
        }
    }

    /// <summary>Decrypts and validates an 80-byte ExtDeviceAuthBlock body.</summary>
    internal static void VerifyExtDeviceAuthBody(byte[] body80, ReadOnlySpan<byte> expectedCertDer)
    {
        if (body80.Length != 80)
        {
            throw new ArgumentException(
                $"kotone: ExtDeviceAuthBlock body must be 80 bytes, got {body80.Length}", nameof(body80));
        }

        var pt80 = AppleFairPlayCrypto.AesCbcDecrypt(ExtAuthKey, ExtAuthIv, body80);
        if (!pt80.AsSpan(16, 8).SequenceEqual(ExtAuthConst8))
        {
            throw new InvalidOperationException("kotone: ExtDeviceAuthBlock const8 mismatch");
        }

        if (BinaryPrimitives.ReadUInt32BigEndian(pt80.AsSpan(44, 4)) != 32)
        {
            throw new InvalidOperationException("kotone: ExtDeviceAuthBlock tail_len != 32");
        }

        if (!expectedCertDer.IsEmpty)
        {
            var leaf = AppleFairPlaySpcContainer.SelectLeafCert(expectedCertDer);
            using (leaf.Certificate)
            {
                if (!pt80.AsSpan(24, 20).SequenceEqual(leaf.Sha1))
                {
                    throw new InvalidOperationException("kotone: ExtDeviceAuthBlock certHash mismatch");
                }
            }
        }
    }

    internal static int SampleSemanticPadLen(int valueLength, Func<int, byte[]>? fill)
    {
        var b = RandByte(fill);
        var extraBlocks = b % 12;
        var basePad = 16 - (valueLength % 16);
        return basePad + 16 * extraBlocks;
    }

    internal static List<AppleFairPlayPaddingBlockSpec> SampleGapDecoys(Func<int, byte[]>? fill)
    {
        var budgetBlocks = RandByte(fill) % 25;
        if (budgetBlocks < 2)
        {
            return [];
        }

        var rem = RandByte(fill) % 16;
        var remBlocks = (int)budgetBlocks;
        var output = new List<AppleFairPlayPaddingBlockSpec>();
        while (remBlocks >= 2)
        {
            var maxBody = remBlocks - 1;
            int totalBlocks;
            if (remBlocks <= 3)
            {
                totalBlocks = maxBody;
            }
            else
            {
                var k = 1 + RandByte(fill) % maxBody;
                if (remBlocks - (1 + k) == 1)
                {
                    k = maxBody;
                }

                totalBlocks = k;
            }

            var vb = RandByte(fill);
            var valueBlocks = vb % totalBlocks;
            output.Add(new AppleFairPlayPaddingBlockSpec(totalBlocks * 16, valueBlocks * 16 + rem));
            remBlocks -= 1 + totalBlocks;
        }

        return output;
    }

    /// <summary>Builds a realistic stream layout for all 19 semantic TLLVs plus gaps.</summary>
    internal static AppleFairPlayStreamLayout SampleDefaultLayout(int keyUriLength, Func<int, byte[]>? fill = null)
    {
        int[] semVLens =
        [
            20,        // 00 SecurityLevelReport
            16,        // 01 AntiReplaySeed
            keyUriLength, // 02 AssetID
            8,         // 03 TransactionID
            4,         // 04 ProtocolVersionUsed
            4,         // 05 ProtocolVersionsSupported
            16,        // 06 ExtClientVersion
            88,        // 07 ExtDeviceAuthBlock
            64,        // 08 ReturnRequest (3 fixed + 5 decoys)
            8,         // 09 StreamingIndicator
            8,         // 10 ExtBuildCapability
            16,        // 11 MediaPlaybackState
            8,         // 12 ExtSessionNonce
            40,        // 13 OfflineSync
            16,        // 14 ClientCapabilities
            16,        // 15 DeviceInfo
            16,        // 16 SessionKeyR1Integrity
            112,       // 17 SessionKeyR1
            21,        // 18 R2
        ];
        var semanticTotals = new Dictionary<ulong, int>(19);
        var gapsBefore = new List<AppleFairPlayPaddingBlockSpec>[19];
        for (var i = 0; i < gapsBefore.Length; i++)
        {
            gapsBefore[i] = [];
        }

        var tailGap = new List<AppleFairPlayPaddingBlockSpec>();
        var padsBeforeRr = 0;
        for (var idx = 0; idx < AppleFairPlayTllv.AllSemanticTags.Length; idx++)
        {
            var tag = AppleFairPlayTllv.AllSemanticTags[idx];
            var vl = semVLens[idx];
            var padLen = SampleSemanticPadLen(vl, fill);
            semanticTotals[tag] = vl + padLen;
            var gapPads = SampleGapDecoys(fill);
            if (idx == 7)
            {
                while (padsBeforeRr + gapPads.Count < 5)
                {
                    var more = SampleGapDecoys(fill);
                    if (more.Count == 0)
                    {
                        more = [new AppleFairPlayPaddingBlockSpec(32, RandByte(fill) % 16)];
                    }

                    gapPads.AddRange(more);
                }
            }

            if (idx < 18)
            {
                gapsBefore[idx + 1].AddRange(gapPads);
            }
            else
            {
                tailGap = gapPads;
            }

            if (idx < 8)
            {
                padsBeforeRr += gapPads.Count;
            }
        }

        return new AppleFairPlayStreamLayout
        {
            SemanticTotals = semanticTotals,
            GapsBefore = gapsBefore,
            TailGap = tailGap,
            ReturnRequestDecoyCount = 5,
        };
    }
}
