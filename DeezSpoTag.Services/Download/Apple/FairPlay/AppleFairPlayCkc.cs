// Ported from amcore-hiro-go v1.2.0 fairplay/ckc.go.
// SyngUp/amcore-hiro-go commit b7345e4325ddd281b621d4f9f2cde5058dc361b0.
// Modified 2026-12-12: translated from Go to C#. Upstream is licensed under
// the GNU AGPL v3; see LICENSE.amcore-hiro-go.txt in this directory.

using System.Buffers.Binary;
using System.Security.Cryptography;

namespace DeezSpoTag.Services.Download.Apple.FairPlay;

/// <summary>Parsed FairPlay Streaming CKC response container.</summary>
public sealed record AppleFairPlayCkcMessage(uint Version, uint Reserved, byte[] Iv, byte[] Payload);

/// <summary>One TLV slab inside a decrypted CKC payload.</summary>
public sealed record AppleFairPlayCkcSlab(ulong Tag, byte[] Value, uint Total);

/// <summary>Unwrapped AES-128 content key and IV from a CKC.</summary>
public sealed record AppleFairPlayCkcKey(byte[] Key, byte[] Iv, byte[] R1, List<AppleFairPlayCkcSlab> Slabs);

public static class AppleFairPlayCkc
{
    public const ulong TagR1Value = 0xEA74C4645D5EFEE9;
    public const ulong TagEncryptedCk = 0x58B38165AF0E3D5A;
    public const ulong TagDurationCk = 0x47ACF6A418CD091A;
    public const ulong TagHdcp = 0x2E52F1530D8DDB4A;

    private const int HeaderLength = 28;
    private const int SlabHeaderLength = 16;

    /// <summary>Parses a raw CKC binary message.</summary>
    public static AppleFairPlayCkcMessage ParseCkc(byte[] data)
    {
        if (data is null || data.Length < HeaderLength)
        {
            throw new ArgumentException(
                $"kotone: CKC shorter than header ({data?.Length ?? 0} < {HeaderLength})", nameof(data));
        }

        var version = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(0, 4));
        var reserved = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(4, 4));
        var iv = data[8..24];
        var payloadLength = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(24, 4));
        if (payloadLength % 16 != 0)
        {
            throw new ArgumentException($"kotone: CKC payload length {payloadLength} not 16-byte aligned");
        }

        if (HeaderLength + (int)payloadLength != data.Length)
        {
            throw new ArgumentException(
                $"kotone: CKC declared {HeaderLength + payloadLength} bytes, got {data.Length}");
        }

        return new AppleFairPlayCkcMessage(version, reserved, iv, data[HeaderLength..]);
    }

    /// <summary>Parses a decrypted CKC TLV stream.</summary>
    public static List<AppleFairPlayCkcSlab> ParseCkcSlabs(byte[] buffer)
    {
        var slabs = new List<AppleFairPlayCkcSlab>();
        var off = 0;
        while (off < buffer.Length)
        {
            if (buffer.Length - off < SlabHeaderLength)
            {
                throw new ArgumentException($"kotone: truncated CKC TLV header at offset {off}");
            }

            var tag = BinaryPrimitives.ReadUInt64BigEndian(buffer.AsSpan(off, 8));
            var total = BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(off + 8, 4));
            var vlen = BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(off + 12, 4));
            if (total % 16 != 0)
            {
                throw new ArgumentException($"kotone: CKC TLV 0x{tag:x16} total {total} not 16-byte aligned");
            }

            if (vlen > total)
            {
                throw new ArgumentException($"kotone: CKC TLV 0x{tag:x16} vlen {vlen} > total {total}");
            }

            var end = off + SlabHeaderLength + (int)total;
            if (end > buffer.Length)
            {
                throw new ArgumentException($"kotone: CKC TLV 0x{tag:x16} overruns buffer at offset {off}");
            }

            slabs.Add(new AppleFairPlayCkcSlab(
                tag,
                buffer.AsSpan(off + SlabHeaderLength, (int)vlen).ToArray(),
                total));
            off = end;
        }

        return slabs;
    }

    /// <summary>Computes the single-block AES-128 encryption of <paramref name="antiReplaySeed"/> under SHA1(R1)[:16] required by the CKC format.</summary>
    public static byte[] CkcWrapKey(byte[] r1, byte[] antiReplaySeed)
    {
        if (antiReplaySeed is null || antiReplaySeed.Length != 16)
        {
            throw new ArgumentException(
                $"kotone: anti-replay seed must be 16 bytes, got {antiReplaySeed?.Length ?? 0}",
                nameof(antiReplaySeed));
        }

        if (r1 is null || r1.Length == 0)
        {
            throw new ArgumentException("kotone: R1 is empty", nameof(r1));
        }

        var sum = SHA1.HashData(r1);
        return AppleFairPlayCrypto.AesSingleBlockEncrypt(sum[..16], antiReplaySeed);
    }

    /// <summary>
    /// Decrypts a CKC message using the SPC session materials (R1, anti-replay seed, SK).
    /// </summary>
    public static AppleFairPlayCkcKey UnwrapCkc(
        AppleFairPlayCkcMessage message, byte[] r1, byte[] antiReplaySeed, byte[] sk)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (sk is null || sk.Length != 16)
        {
            throw new ArgumentException($"kotone: session key must be 16 bytes, got {sk?.Length ?? 0}", nameof(sk));
        }

        var wrapKey = CkcWrapKey(r1, antiReplaySeed);
        var plain = AppleFairPlayCrypto.AesCbcDecrypt(wrapKey, message.Iv, message.Payload);
        var slabs = ParseCkcSlabs(plain);
        var byTag = new Dictionary<ulong, AppleFairPlayCkcSlab>();
        foreach (var slab in slabs)
        {
            byTag[slab.Tag] = slab;
        }

        if (!byTag.TryGetValue(TagEncryptedCk, out var encSlab))
        {
            throw new InvalidOperationException("kotone: CKC has no EncryptedCK block");
        }

        if (byTag.TryGetValue(TagR1Value, out var r1Slab) && !r1Slab.Value.AsSpan().SequenceEqual(r1))
        {
            throw new InvalidOperationException("kotone: CKC R1 does not echo the SPC R1");
        }

        if (encSlab.Value.Length != 32)
        {
            throw new ArgumentException($"kotone: EncryptedCK must be 32 bytes, got {encSlab.Value.Length}");
        }

        var contentIv = encSlab.Value[0..16];
        var contentKey = AppleFairPlayCrypto.AesSingleBlockDecrypt(sk, encSlab.Value[16..32]);
        return new AppleFairPlayCkcKey(contentKey, contentIv, (byte[])r1.Clone(), slabs);
    }
}
