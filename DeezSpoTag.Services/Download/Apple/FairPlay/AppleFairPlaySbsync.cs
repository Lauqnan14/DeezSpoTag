// Ported from amcore-hiro-go v1.2.0 fairplay/sbsync.go.
// SyngUp/amcore-hiro-go commit b7345e4325ddd281b621d4f9f2cde5058dc361b0.
// Modified 2026-12-12: translated from Go to C#. Upstream is licensed under
// the GNU AGPL v3; see LICENSE.amcore-hiro-go.txt in this directory.

using System.Buffers.Binary;
using System.Security.Cryptography;

namespace DeezSpoTag.Services.Download.Apple.FairPlay;

/// <summary>Optional deterministic overrides for sbsync generation.</summary>
public sealed class AppleFairPlaySbsyncOptions
{
    public byte[]? Context { get; init; }
    public long Timestamp { get; init; }
    public byte[]? Nonce4 { get; init; }
    public byte[]? Tlv8 { get; init; }
    public byte[]? Tlv9 { get; init; }
    public byte[]? Tlv10 { get; init; }
    public byte[]? Tlv11 { get; init; }
    public byte[]? Tlv12 { get; init; }
    public byte[]? Tlv13 { get; init; }
    public List<byte[]>? TlvPads { get; init; }
    public Func<int, byte[]>? RandomFill { get; init; }
}

/// <summary>One parsed TLV entry from a decrypted sbsync plaintext.</summary>
public sealed record AppleFairPlaySbsyncTlv(int Index, string Name, bool TagOk, byte[] Value, byte[] Pad);

/// <summary>Result of decrypting a 708-byte sbsync packet.</summary>
public sealed record AppleFairPlayDecodedSbsyncPacket(
    bool HeaderOk,
    bool MacOk,
    byte[] Context,
    byte[] H20,
    byte[] MacKey,
    byte[] RawK16,
    byte[] Plain672,
    List<AppleFairPlaySbsyncTlv> Tlvs);

/// <summary>Pure 708-byte sbsync packet generation, key derivation, and decryption.</summary>
public static class AppleFairPlaySbsync
{
    public const uint SyncTypeTrack = 302;
    public const uint SyncTypeLease = 308;
    public const int PacketLength = 708;
    public const int PlaintextLength = 672;

    private const long FsiExpiryWindowSeconds = 30L * 86400;
    private const int ProvBlobDefaultLength = 103;

    private static readonly byte[] Header4B = [0x04, 0x02, 0x00, 0x01];
    private static readonly byte[] MacKeyMask20B =
    [
        0x29, 0x8b, 0x81, 0xfb, 0xf2, 0x21, 0x8c, 0xfd, 0xf4, 0xda,
        0xfd, 0x4f, 0x09, 0x99, 0x0e, 0xa5, 0xc6, 0x7a, 0x26, 0xc1,
    ];
    private static readonly byte[] Wb3MasterKey =
    [
        0x7a, 0x95, 0x7c, 0x7b, 0xca, 0x06, 0xe4, 0x62,
        0x2d, 0x6c, 0xea, 0xaa, 0xc9, 0x39, 0xc6, 0x90,
    ];
    private static readonly byte[] InnerIv16B =
    [
        0x26, 0xec, 0x5a, 0xf1, 0x2f, 0x71, 0xab, 0x6a,
        0xd2, 0x94, 0x3e, 0xae, 0x68, 0x4d, 0xd8, 0xc3,
    ];
    private static readonly byte[] Tlv2Const42 = [0x00, 0x00, 0x00, 0x42];
    private static readonly byte[] Tlv3Const0 = [0x00, 0x00, 0x00, 0x00];
    private static readonly byte[] Tlv4Version = [0x01, 0x49, 0x00, 0x00];
    private static readonly byte[] Tlv12Const =
        [0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
    private static readonly byte[] Tlv13Const =
        [0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x05, 0x00, 0x00, 0x02];

    private sealed record TlvSpec(string Name, byte[] Tag, int PaddedLength, int DefaultValueLength);

    private static readonly TlvSpec[] TlvSpecs =
    [
        new("sync_type", [0x0f, 0xce, 0x65, 0x14, 0xf2, 0xff, 0x48, 0x60], 16, 4),
        new("dsid", [0x8e, 0x33, 0x8e, 0xd8, 0xf2, 0x5c, 0x1c, 0xa1], 16, 8),
        new("const_42", [0x5f, 0xca, 0xc2, 0xce, 0x0b, 0x03, 0xac, 0x4a], 16, 4),
        new("const_0", [0x31, 0xae, 0xc4, 0x9c, 0x4e, 0x24, 0xb1, 0x22], 16, 4),
        new("version_0149", [0x99, 0x1c, 0xf0, 0x4a, 0xdd, 0xdb, 0x79, 0x3e], 16, 4),
        new("unix_ts", [0x19, 0x12, 0x44, 0xa8, 0x20, 0x46, 0x60, 0x3d], 16, 8),
        new("in_payload_60", [0x7c, 0xec, 0x55, 0x8d, 0x74, 0x1c, 0xf3, 0xf5], 64, 60),
        new("nonce_4b", [0x2c, 0x23, 0xca, 0xc3, 0xac, 0x54, 0x1d, 0x05], 16, 4),
        new("token_48b", [0x9c, 0x89, 0xd5, 0x89, 0x22, 0x4c, 0x9b, 0x38], 64, 48),
        new("field_16b", [0x55, 0x81, 0xca, 0xa1, 0xd0, 0xa8, 0x45, 0xb3], 32, 16),
        new("prov_blob_103", [0x8a, 0xe0, 0x76, 0xc3, 0xbc, 0xdf, 0xd5, 0xd8], 112, 103),
        new("fsi_expiry", [0x38, 0xed, 0x59, 0x84, 0xca, 0x76, 0x52, 0x9d], 16, 8),
        new("const_16b", [0xc4, 0x82, 0x73, 0x00, 0x0e, 0x5f, 0x48, 0x95], 32, 16),
        new("const_12b", [0xbd, 0xc3, 0x67, 0x84, 0x3c, 0xf5, 0x68, 0x53], 16, 12),
    ];

    /// <summary>Extracts the 18-byte machine ID from the 36-hex first segment of a GUID.</summary>
    public static byte[] MachineId18FromGuid(string guid)
    {
        var trimmed = guid?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            throw new ArgumentException("sbsync: guid must be non-empty", nameof(guid));
        }

        var first = trimmed.Split('.')[0];
        if (first.Length != 36)
        {
            throw new ArgumentException(
                $"sbsync: guid first segment must be 36 hex chars, got {first.Length}", nameof(guid));
        }

        byte[] raw;
        try
        {
            raw = Convert.FromHexString(first);
        }
        catch (FormatException ex)
        {
            throw new ArgumentException($"sbsync: invalid hex in guid first segment: {ex.Message}", nameof(guid), ex);
        }

        if (raw.Length != 18)
        {
            throw new ArgumentException($"sbsync: machine_id18 must be 18 bytes, got {raw.Length}", nameof(guid));
        }

        return raw;
    }

    /// <summary>Computes H20, MAC key (20B), and AES-128 session key (16B).</summary>
    public static (byte[] H20, byte[] MacKey, byte[] RawK16) DeriveKeys(
        byte[] context12, ulong dsid, byte[] machineId18)
    {
        if (context12 is null || context12.Length != 12 || machineId18 is null || machineId18.Length != 18)
        {
            throw new ArgumentException("sbsync: context must be 12B and machineID18 must be 18B");
        }

        var msg42 = new byte[42];
        Header4B.AsSpan().CopyTo(msg42);
        machineId18.AsSpan().CopyTo(msg42.AsSpan(4, 18));
        BinaryPrimitives.WriteUInt64BigEndian(msg42.AsSpan(22, 8), dsid);
        context12.AsSpan().CopyTo(msg42.AsSpan(30, 12));

        var h20 = SHA1.HashData(msg42);
        var macKey = new byte[20];
        for (var i = 0; i < 20; i++)
        {
            macKey[i] = (byte)(h20[i] ^ MacKeyMask20B[i]);
        }

        var rawK16 = AppleFairPlayCrypto.AesSingleBlockEncrypt(Wb3MasterKey, h20[..16]);
        return (h20, macKey, rawK16);
    }

    /// <summary>
    /// Creates a 708-byte sbsync packet bound to dsid, syncType, 60-byte
    /// profile data, and the 18-byte machine ID.
    /// </summary>
    public static byte[] GenerateSbsync(
        ulong dsid, uint syncType, byte[] in60, byte[] machineId18, AppleFairPlaySbsyncOptions? options = null)
    {
        if (in60 is null || in60.Length != 60)
        {
            throw new ArgumentException($"sbsync: in60 must be 60 bytes, got {in60?.Length ?? 0}", nameof(in60));
        }

        if (machineId18 is null || machineId18.Length != 18)
        {
            throw new ArgumentException(
                $"sbsync: machineID18 must be 18 bytes, got {machineId18?.Length ?? 0}", nameof(machineId18));
        }

        var opts = options ?? new AppleFairPlaySbsyncOptions();
        byte[] Fill(int count) => AppleFairPlayFields.FillRandom(opts.RandomFill, count);

        var ctx = opts.Context ?? Fill(12);
        if (ctx.Length != 12)
        {
            throw new ArgumentException($"sbsync: context must be 12 bytes, got {ctx.Length}", nameof(opts.Context));
        }

        var timestamp = opts.Timestamp != 0 ? opts.Timestamp : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var n4 = opts.Nonce4 ?? Fill(4);
        var t8 = opts.Tlv8 ?? Fill(48);
        var t9 = opts.Tlv9 ?? BuildTimestampField(timestamp);
        var t10 = opts.Tlv10 ?? Fill(ProvBlobDefaultLength);
        var t11 = opts.Tlv11 ?? BuildExpiryField(timestamp, syncType);
        var t12 = opts.Tlv12 ?? Tlv12Const;
        var t13 = opts.Tlv13 ?? Tlv13Const;
        if (n4.Length != 4 || t8.Length != 48 || t9.Length != 16 || t10.Length is < 1 or > 112
            || t11.Length != 8 || t12.Length != 16 || t13.Length is < 1 or > 16)
        {
            throw new ArgumentException("sbsync: invalid TLV field lengths");
        }

        byte[] syncBuf = Be32(syncType);
        byte[] dsidBuf = Be64(dsid);
        var tsBuf = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(tsBuf, (ulong)timestamp);

        byte[][] values =
        [
            syncBuf,
            dsidBuf,
            Tlv2Const42,
            Tlv3Const0,
            Tlv4Version,
            tsBuf,
            in60,
            n4,
            t8,
            t9,
            t10,
            t11,
            t12,
            t13,
        ];
        if (opts.TlvPads is not null && opts.TlvPads.Count != 14)
        {
            throw new ArgumentException($"sbsync: TLVPads must have 14 entries, got {opts.TlvPads.Count}");
        }

        using var plain = new MemoryStream(PlaintextLength);
        for (var i = 0; i < TlvSpecs.Length; i++)
        {
            var spec = TlvSpecs[i];
            var val = values[i];
            var padLength = spec.PaddedLength - val.Length;
            if (padLength < 0)
            {
                throw new ArgumentException(
                    $"sbsync: TLV #{i} value len {val.Length} exceeds padded len {spec.PaddedLength}");
            }

            byte[] pad;
            if (opts.TlvPads is not null)
            {
                pad = opts.TlvPads[i];
                if (pad.Length != padLength)
                {
                    throw new ArgumentException($"sbsync: TLV #{i} pad len {pad.Length} != {padLength}");
                }
            }
            else
            {
                pad = padLength > 0 ? Fill(padLength) : [];
            }

            var header = new byte[16];
            spec.Tag.AsSpan().CopyTo(header);
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(8, 4), (uint)spec.PaddedLength);
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(12, 4), (uint)val.Length);
            plain.Write(header);
            plain.Write(val);
            plain.Write(pad);
        }

        var plainBytes = plain.ToArray();
        if (plainBytes.Length != PlaintextLength)
        {
            throw new InvalidOperationException(
                $"sbsync: internal plaintext length {plainBytes.Length} != {PlaintextLength}");
        }

        var (_, macKey, rawK16) = DeriveKeys(ctx, dsid, machineId18);
        var ciphertext = AppleFairPlayCrypto.AesCbcEncrypt(rawK16, InnerIv16B, plainBytes);

        var packet = new byte[PacketLength];
        Header4B.AsSpan().CopyTo(packet);
        ctx.AsSpan().CopyTo(packet.AsSpan(4, 12));
        ciphertext.AsSpan().CopyTo(packet.AsSpan(16, PlaintextLength));
        using (var hmac = new HMACSHA1(macKey))
        {
            var mac = hmac.ComputeHash(packet[..688]);
            mac.AsSpan().CopyTo(packet.AsSpan(688, 20));
        }

        return packet;
    }

    /// <summary>Verifies the HMAC-SHA1 and decrypts a 708-byte sbsync packet.</summary>
    public static AppleFairPlayDecodedSbsyncPacket DecryptSbsync(byte[] packet, ulong dsid, byte[] machineId18)
    {
        if (packet is null || packet.Length != PacketLength)
        {
            throw new ArgumentException(
                $"sbsync: packet must be {PacketLength} bytes, got {packet?.Length ?? 0}", nameof(packet));
        }

        var ctx = packet[4..16];
        var (h20, macKey, rawK16) = DeriveKeys(ctx, dsid, machineId18);
        byte[] computedMac;
        using (var hmac = new HMACSHA1(macKey))
        {
            computedMac = hmac.ComputeHash(packet[..688]);
        }

        var macOk = CryptographicOperations.FixedTimeEquals(computedMac, packet.AsSpan(688, 20));
        var plain = AppleFairPlayCrypto.AesCbcDecrypt(rawK16, InnerIv16B, packet[16..688]);
        List<AppleFairPlaySbsyncTlv> tlvs;
        try
        {
            tlvs = ParsePlaintext672(plain);
        }
        catch (Exception) when (macOk)
        {
            throw;
        }

        return new AppleFairPlayDecodedSbsyncPacket(
            packet.AsSpan(0, 4).SequenceEqual(Header4B),
            macOk,
            ctx,
            h20,
            macKey,
            rawK16,
            plain,
            tlvs);
    }

    private static byte[] BuildTimestampField(long timestamp)
    {
        var field = new byte[16];
        BinaryPrimitives.WriteUInt64BigEndian(field.AsSpan(8, 8), (ulong)timestamp);
        return field;
    }

    private static byte[] BuildExpiryField(long timestamp, uint syncType)
    {
        var expiry = syncType == 303 ? timestamp : timestamp + FsiExpiryWindowSeconds;
        var field = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(field, (ulong)expiry);
        return field;
    }

    private static byte[] Be32(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] Be64(ulong value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, value);
        return bytes;
    }

    private static List<AppleFairPlaySbsyncTlv> ParsePlaintext672(byte[] plain)
    {
        if (plain.Length != PlaintextLength)
        {
            throw new ArgumentException($"sbsync: plaintext must be {PlaintextLength} bytes");
        }

        var output = new List<AppleFairPlaySbsyncTlv>(TlvSpecs.Length);
        var off = 0;
        for (var i = 0; i < TlvSpecs.Length; i++)
        {
            var spec = TlvSpecs[i];
            if (off + 16 > PlaintextLength)
            {
                throw new ArgumentException($"sbsync: TLV #{i} truncated");
            }

            var tag = plain.AsSpan(off, 8);
            var plen = (int)BinaryPrimitives.ReadUInt32BigEndian(plain.AsSpan(off + 8, 4));
            var vlen = (int)BinaryPrimitives.ReadUInt32BigEndian(plain.AsSpan(off + 12, 4));
            if (vlen > plen || off + 16 + plen > PlaintextLength)
            {
                throw new ArgumentException($"sbsync: TLV #{i} invalid plen={plen} vlen={vlen}");
            }

            output.Add(new AppleFairPlaySbsyncTlv(
                i,
                spec.Name,
                tag.SequenceEqual(spec.Tag),
                plain.AsSpan(off + 16, vlen).ToArray(),
                plain.AsSpan(off + 16 + vlen, plen - vlen).ToArray()));
            off += 16 + plen;
        }

        if (off != PlaintextLength)
        {
            throw new ArgumentException($"sbsync: trailing bytes at offset {off}");
        }

        return output;
    }
}
