// Ported from amcore-hiro-go v1.2.0 account/provisioning.go (generated
// adjust routines in AppleAccountProvisioningAdjustGenerated.cs).
// SyngUp/amcore-hiro-go commit b7345e4325ddd281b621d4f9f2cde5058dc361b0.
// Modified 2026-12-12: translated from Go to C#. Upstream is licensed under
// the GNU AGPL v3; see LICENSE.amcore-hiro-go.txt in the sibling FairPlay
// directory.

using System.Buffers.Binary;
using System.Security.Cryptography;

namespace DeezSpoTag.Services.Download.Apple.Account;

/// <summary>Random entropy embedded in a provisioning start body.</summary>
public sealed record AppleProvisioningBodyEntropy(
    byte[] SessionRandom,
    byte[] FirstNonce,
    byte[] SecondNonce,
    byte[] Padding);

internal sealed record AppleProvMatrixColumn(byte SourceByte, byte RowMask, byte[] ColumnMap);

internal sealed record AppleProvMatrixCodec(byte Offset, byte[] BasisOffset, AppleProvMatrixColumn[] Columns);

internal sealed class AppleResponseKeyParams
{
    internal required AppleProvMatrixCodec[] InputMatrixCodecs { get; init; }
    internal required byte[][] EncodedKeyMaps { get; init; }
    internal required byte[][] DecodedKeyMaps { get; init; }
    internal required byte[] RoundKeyMasks { get; init; }
}

internal sealed record AppleSpimParams(byte[] Key, byte[] Iv);

internal sealed class AppleProvStartParams
{
    internal byte[] SelectorKey { get; init; } = [];
    internal byte[] SelectorIv { get; init; } = [];
    internal byte[] SelectorInputMask { get; init; } = [];
    internal byte[] Hardware { get; init; } = [];
    internal AppleSpimParams Spim { get; init; } = new([], []);
    internal AppleResponseKeyParams ResponseKey { get; init; } = new()
    {
        InputMatrixCodecs = [],
        EncodedKeyMaps = [],
        DecodedKeyMaps = [],
        RoundKeyMasks = [],
    };
    internal byte[] HashSuffix { get; init; } = [];
    internal byte[] DigestKey { get; init; } = [];
}

internal sealed class AppleProvEndParams
{
    internal AppleSpimParams Spim { get; init; } = new([], []);
    internal AppleResponseKeyParams ResponseKey { get; init; } = new()
    {
        InputMatrixCodecs = [],
        EncodedKeyMaps = [],
        DecodedKeyMaps = [],
        RoundKeyMasks = [],
    };
    internal byte[] KeyDerivationKey { get; init; } = [];
    internal byte[] AuthKey { get; init; } = [];
}

/// <summary>Store provisioning (StartProvisioning -> finish) session logic.</summary>
public static class AppleAccountProvisioning
{
    private const int ProvStateSize = 384;
    private const int ProvStorePacketLength = 260;
    private const int ProvChallengeMin = 324;
    private const uint ProvPtmMarker = 0xED9281D8;

    private static uint ProvRotl8(uint value, uint count)
    {
        unchecked
        {
            value &= 0xFF;
            var c = count & 7;
            return ((value << (int)c) | (value >> (int)(8 - c))) & 0xFF;
        }
    }

    private static AppleProvMatrixCodec ReadProvMatrixCodec(AppleAccountParamReader reader)
    {
        var offset = reader.ReadByte();
        var basis = reader.Read(8);
        var columns = new AppleProvMatrixColumn[8];
        for (var i = 0; i < 8; i++)
        {
            var sourceByte = reader.ReadByte();
            var rowMask = reader.ReadByte();
            var columnMap = reader.Read(8);
            columns[i] = new AppleProvMatrixColumn(sourceByte, rowMask, columnMap);
        }

        return new AppleProvMatrixCodec(offset, basis, columns);
    }

    private static AppleResponseKeyParams ReadResponseKeyParams(AppleAccountParamReader reader)
    {
        var codecs = new AppleProvMatrixCodec[4];
        for (var i = 0; i < 4; i++)
        {
            codecs[i] = ReadProvMatrixCodec(reader);
        }

        var encoded = new byte[4][];
        for (var i = 0; i < 4; i++)
        {
            encoded[i] = reader.Read(8);
        }

        var decoded = new byte[4][];
        for (var i = 0; i < 4; i++)
        {
            decoded[i] = reader.Read(8);
        }

        var masks = reader.Read(176);
        return new AppleResponseKeyParams
        {
            InputMatrixCodecs = codecs,
            EncodedKeyMaps = encoded,
            DecodedKeyMaps = decoded,
            RoundKeyMasks = masks,
        };
    }

    internal static AppleProvStartParams ParseProvStartParams()
    {
        var reader = new AppleAccountParamReader(AppleAccountTables.AdiParamRequestData);
        var selectorKey = reader.Read(16);
        var selectorIv = reader.Read(16);
        var selectorMask = reader.Read(16);
        var hardware = reader.Read(272);
        var spimKey = reader.Read(16);
        var spimIv = reader.Read(16);
        var responseKey = ReadResponseKeyParams(reader);
        var hashSuffix = reader.Read(24);
        var digestKey = reader.Read(16);
        if (reader.Cursor != 988)
        {
            throw new InvalidOperationException($"auth: request params cursor {reader.Cursor} != 988");
        }

        return new AppleProvStartParams
        {
            SelectorKey = selectorKey,
            SelectorIv = selectorIv,
            SelectorInputMask = selectorMask,
            Hardware = hardware,
            Spim = new AppleSpimParams(spimKey, spimIv),
            ResponseKey = responseKey,
            HashSuffix = hashSuffix,
            DigestKey = digestKey,
        };
    }

    /// <summary>Returns the 272-byte hardware parameter block from the start params.</summary>
    public static byte[] GetStartHardwareParams() => ParseProvStartParams().Hardware;

    internal static AppleProvEndParams ParseProvEndParams()
    {
        var reader = new AppleAccountParamReader(AppleAccountTables.AdiParamEndData);
        var spimKey = reader.Read(16);
        var spimIv = reader.Read(16);
        var responseKey = ReadResponseKeyParams(reader);
        var keyDerivationKey = reader.Read(16);
        var authKey = reader.Read(16);
        if (reader.Cursor != reader.Length)
        {
            throw new InvalidOperationException("auth: unread bytes in end parameters");
        }

        return new AppleProvEndParams
        {
            Spim = new AppleSpimParams(spimKey, spimIv),
            ResponseKey = responseKey,
            KeyDerivationKey = keyDerivationKey,
            AuthKey = authKey,
        };
    }

    private static byte[] InvertByteMap(byte[] basis)
    {
        var rows = new ushort[8];
        for (uint row = 0; row < 8; row++)
        {
            var val = (ushort)(1 << (int)(8 + row));
            for (uint col = 0; col < 8; col++)
            {
                if ((basis[col] & (1 << (int)row)) != 0)
                {
                    val |= (ushort)(1 << (int)col);
                }
            }

            rows[row] = val;
        }

        for (uint col = 0; col < 8; col++)
        {
            var pivot = (int)col;
            while (pivot < 8 && (rows[pivot] & (1 << (int)col)) == 0)
            {
                pivot++;
            }

            if (pivot == 8)
            {
                throw new InvalidOperationException("auth: singular linear map");
            }

            (rows[col], rows[pivot]) = (rows[pivot], rows[col]);
            for (var row = 0; row < 8; row++)
            {
                if (row != (int)col && (rows[row] & (1 << (int)col)) != 0)
                {
                    rows[row] ^= rows[col];
                }
            }
        }

        var inv = new byte[8];
        for (uint col = 0; col < 8; col++)
        {
            for (uint row = 0; row < 8; row++)
            {
                if ((rows[row] & (1 << (int)(8 + col))) != 0)
                {
                    inv[col] |= (byte)(1 << (int)row);
                }
            }
        }

        return inv;
    }

    private static byte[] DecodeResponseKey(byte[] material, AppleResponseKeyParams parameters)
    {
        if (material.Length != 240)
        {
            throw new ArgumentException($"auth: expected 240B SPIM material, got {material.Length}", nameof(material));
        }

        var encMat = material[176..240];
        var inverses = new byte[4][];
        for (var idx = 0; idx < 4; idx++)
        {
            var codec = parameters.InputMatrixCodecs[idx];
            var basis = (byte[])codec.BasisOffset.Clone();
            foreach (var col in codec.Columns)
            {
                if (col.SourceByte >= encMat.Length)
                {
                    throw new InvalidOperationException("auth: invalid SPIM matrix source byte");
                }

                var img = AppleAccountCryptoUtil.ApplyLinear(col.ColumnMap, encMat[col.SourceByte]);
                for (var bit = 0; bit < 8; bit++)
                {
                    if (((col.RowMask >> bit) & 1) != 0)
                    {
                        basis[bit] ^= img;
                    }
                }
            }

            inverses[idx] = InvertByteMap(basis);
        }

        var schedule = new byte[11][];
        for (var i = 0; i < 11; i++)
        {
            schedule[i] = new byte[16];
        }

        for (var pos = 0; pos < 176; pos++)
        {
            var row = pos % 4;
            var encoded = (byte)(
                AppleAccountCryptoUtil.ApplyLinear(parameters.EncodedKeyMaps[row], material[pos])
                ^ parameters.RoundKeyMasks[pos]);
            var decoded = AppleAccountCryptoUtil.ApplyLinear(inverses[row], encoded);
            schedule[pos / 16][pos % 16] =
                AppleAccountCryptoUtil.ApplyLinear(parameters.DecodedKeyMaps[row], decoded);
        }

        var expanded = AppleAccountCryptoUtil.ExpandAes128Key(schedule[0]);
        for (var i = 0; i < 11; i++)
        {
            if (!expanded[i].AsSpan().SequenceEqual(schedule[i]))
            {
                throw new InvalidOperationException("auth: SPIM response round keys do not form an AES-128 schedule");
            }
        }

        return schedule[0];
    }

    private static byte[] DecodeSpimMaterial(byte[] ciphertext, AppleSpimParams parameters)
    {
        if (ciphertext.Length != 240)
        {
            throw new ArgumentException(
                $"auth: expected 240B SPIM ciphertext, got {ciphertext.Length}", nameof(ciphertext));
        }

        var prev = parameters.Iv;
        var output = new byte[240];
        for (var off = 0; off < 240; off += 16)
        {
            var block = ciphertext[off..(off + 16)];
            var plain = AppleAccountCryptoUtil.AesBlockDecrypt(parameters.Key, block);
            for (var i = 0; i < 16; i++)
            {
                output[off + i] = (byte)(plain[i] ^ prev[i]);
            }

            prev = block;
        }

        return output;
    }

    private static void ProvMixState(byte[] state, bool distanceForward)
    {
        unchecked
        {
            for (var i = 0; i < 1536; i++)
            {
                byte first, second, third;
                if (distanceForward)
                {
                    first = state[(i + ProvStateSize - 13) % ProvStateSize];
                    second = state[(i + ProvStateSize - 57) % ProvStateSize];
                    third = state[(i + ProvStateSize - 155) % ProvStateSize];
                }
                else
                {
                    var u = (uint)i;
                    first = state[(int)((u - 13) % ProvStateSize)];
                    second = state[(int)((u - 57) % ProvStateSize)];
                    third = state[(int)((u - 155) % ProvStateSize)];
                }

                var slot = i % ProvStateSize;
                var v = state[slot];
                v = (byte)((v ^ (byte)ProvRotl8(first, 3)) + (byte)ProvRotl8(second, 5) - (byte)ProvRotl8(third, 7));
                state[slot] = v;
            }
        }
    }

    private static byte[] MakeProvisioningHardwareSeed(byte[] hwHash, byte[] parameters)
    {
        if (hwHash.Length != 20 || parameters.Length != 128)
        {
            throw new ArgumentException("auth: expected 20B hardware hash and 128B params");
        }

        var lenSum = 43;
        for (var i = 0; i < 146; i++)
        {
            lenSum = (lenSum + 14 * (hwHash[i % 20] % 177)) % 177;
        }

        var output = new byte[80 + lenSum];
        Array.Fill(output, (byte)0xE5);
        var state = new byte[ProvStateSize];
        for (var i = 0; i < ProvStateSize; i++)
        {
            state[i] = hwHash[i % 20];
        }

        ProvMixState(state, distanceForward: true);
        AppleAccountProvisioningAdjustGenerated.AdjustHardwareSeed(state, output, parameters);
        var size = output.Length;
        for (var i = 0; i < ProvStateSize; i++)
        {
            output[i % size] ^= state[i];
        }

        unchecked
        {
            for (var i = 0; i < 256; i++)
            {
                var first = output[(i + size - (7 % size)) % size];
                var second = output[(i + size - (37 % size)) % size];
                var third = output[(i + size - (177 % size)) % size];
                output[i % size] ^= (byte)(
                    (byte)ProvRotl8(first, 1) ^ (byte)ProvRotl8(second, 6) ^ (byte)ProvRotl8(third, 5));
            }

            for (var i = 0; i < output.Length; i++)
            {
                output[i] = (byte)(output[i] - 0x92);
            }
        }

        return output;
    }

    private static byte[] MixProvisioningHardwareSeed(byte[] data, byte[] parameters)
    {
        if (data.Length is < 80 or > 256 || parameters.Length != 128)
        {
            throw new ArgumentException("auth: expected 80..256B seed and 128B params");
        }

        var n = data.Length;
        var lenSum = 11;
        unchecked
        {
            for (var i = 0; i < n + 172; i++)
            {
                var dec = (byte)(data[i % n] + 0x92);
                lenSum = (lenSum + 34 * (dec % 41)) % 41;
            }
        }

        var output = new byte[20 + lenSum];
        Array.Fill(output, (byte)0x87);
        var state = new byte[ProvStateSize];
        unchecked
        {
            for (var i = 0; i < ProvStateSize; i++)
            {
                state[i] = (byte)(data[i % n] + 0x92);
            }
        }

        ProvMixState(state, distanceForward: false);
        AppleAccountProvisioningAdjustGenerated.AdjustHardwareMixer(state, output, parameters);
        var size = output.Length;
        for (var i = 0; i < ProvStateSize; i++)
        {
            output[i % size] ^= state[i];
        }

        unchecked
        {
            for (var i = 0; i < 256; i++)
            {
                var u = (uint)i;
                var first = output[(int)((u - 7) % (uint)size)];
                var second = output[(int)((u - 37) % (uint)size)];
                var third = output[(int)((u - 177) % (uint)size)];
                output[i % size] ^= (byte)(
                    (byte)ProvRotl8(first, 1) ^ (byte)ProvRotl8(second, 6) ^ (byte)ProvRotl8(third, 5));
            }
        }

        return output;
    }

    /// <summary>Computes the 20-byte hardware digest from a 20-byte hardware hash and 256B params.</summary>
    public static byte[] MakeProvisioningHardwareDigest(byte[] hwHash, byte[] params256)
    {
        if (params256.Length != 256)
        {
            throw new ArgumentException("auth: expected 256B hardware params", nameof(params256));
        }

        var seed = MakeProvisioningHardwareSeed(hwHash, params256[..128]);
        var mixed = MixProvisioningHardwareSeed(seed, params256[128..256]);
        return SHA1.HashData(mixed);
    }

    private static byte[] EncryptProvInput(byte[] data, byte[] key, byte[] iv, byte[] inputMask)
    {
        if (data.Length != 32)
        {
            throw new ArgumentException("auth: expected 32B provisioning input", nameof(data));
        }

        var prev = (byte[])iv.Clone();
        var output = new byte[32];
        for (var off = 0; off < 32; off += 16)
        {
            var block = new byte[16];
            for (var i = 0; i < 16; i++)
            {
                block[i] = (byte)(data[off + i] ^ inputMask[i] ^ prev[i]);
            }

            var enc = AppleAccountCryptoUtil.AesBlockEncrypt(key, block);
            prev = enc;
            enc.AsSpan().CopyTo(output.AsSpan(off, 16));
        }

        return output;
    }

    private static byte[] TakeSelectorEntropy(byte[] randomBytes)
    {
        var output = new List<byte>(32);
        foreach (var b in randomBytes)
        {
            if (b != 0)
            {
                output.Add(b);
                if (output.Count == 32)
                {
                    return output.ToArray();
                }
            }
        }

        throw new ArgumentException("auth: provisioning selector needs 32 nonzero random bytes", nameof(randomBytes));
    }

    private static bool HasEndPacketFormat(byte[] packet)
    {
        if (packet.Length is not (311 or 375 or 487 or 503))
        {
            return false;
        }

        var version = BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(0, 4));
        var payloadSize = BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(20, 4));
        var marker = BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(packet.Length - 31, 4));
        return version == 4 && (int)payloadSize == packet.Length - 55 && marker == ProvPtmMarker;
    }

    private static byte[] TransformEndDigest(byte[] digest, byte[] key)
    {
        var enc = AppleAccountCryptoUtil.AesBlockEncrypt(key, digest[..16]);
        var output = new byte[20];
        enc.AsSpan().CopyTo(output);
        digest.AsSpan(16, 4).CopyTo(output.AsSpan(16, 4));
        return output;
    }

    private static bool VerifyEndPacket(byte[] packet, byte[] authKey)
    {
        if (!HasEndPacketFormat(packet))
        {
            return false;
        }

        var sum = SHA1.HashData(packet.AsSpan(4, packet.Length - 31));
        var expected = TransformEndDigest(sum, authKey);
        return CryptographicOperations.FixedTimeEquals(expected, packet.AsSpan(packet.Length - 27, 20));
    }

    internal static byte[] TakeSelectorEntropyPublic(byte[] randomBytes) => TakeSelectorEntropy(randomBytes);

    internal static byte[] EncryptProvInputPublic(byte[] data, byte[] key, byte[] iv, byte[] inputMask)
        => EncryptProvInput(data, key, iv, inputMask);

    internal static byte[] DecodeSpimMaterialPublic(byte[] ciphertext, AppleSpimParams parameters)
        => DecodeSpimMaterial(ciphertext, parameters);

    internal static byte[] DecodeResponseKeyPublic(byte[] material, AppleResponseKeyParams parameters)
        => DecodeResponseKey(material, parameters);

    internal static bool VerifyEndPacketPublic(byte[] packet, byte[] authKey) => VerifyEndPacket(packet, authKey);

    internal static AppleStoreProvisioningSession NewProvisioningSession(
        byte[] challenge, byte[] selectorRandom, byte[] hwHash, AppleProvisioningBodyEntropy entropy,
        byte[] nonce, uint unixSeconds)
        => new(challenge, selectorRandom, hwHash, entropy, nonce, unixSeconds);

    internal static AppleAccountStateBody ParseProvEndAndFinish(
        AppleStoreProvisioningSession session, byte[] ptm, byte[] trustKey)
        => session.Finish(ptm, trustKey);

    internal static AppleProvEndParams GetProvEndParamsForTest() => ParseProvEndParams();
}

/// <summary>StartProvisioning -> EndProvisioning handshake building a Store ADI StateBody.</summary>
public sealed class AppleStoreProvisioningSession
{
    private readonly byte[] _challenge;
    private readonly byte[] _startBody;
    private readonly byte[] _packet;

    public AppleStoreProvisioningSession(
        byte[] challenge, byte[] selectorRandom, byte[] hwHash, AppleProvisioningBodyEntropy entropy,
        byte[] nonce, uint unixSeconds)
    {
        if (nonce.Length != 16 || hwHash.Length != 20)
        {
            throw new ArgumentException("auth: nonce must be 16B and hardware_hash 20B");
        }

        if (entropy.SessionRandom.Length != 32 || entropy.FirstNonce.Length != 20
            || entropy.SecondNonce.Length != 20 || entropy.Padding.Length != 12)
        {
            throw new ArgumentException("auth: invalid bodyEntropy lengths", nameof(entropy));
        }

        if (challenge.Length < 324)
        {
            throw new ArgumentException("auth: provisioning challenge truncated", nameof(challenge));
        }

        if (BinaryPrimitives.ReadUInt32BigEndian(challenge.AsSpan(0, 4)) != 4
            || BinaryPrimitives.ReadUInt32BigEndian(challenge.AsSpan(4, 4)) != 240
            || BinaryPrimitives.ReadUInt32BigEndian(challenge.AsSpan(264, 4)) != 52
            || BinaryPrimitives.ReadUInt32BigEndian(challenge.AsSpan(268, 4)) != 4)
        {
            throw new ArgumentException("auth: unsupported provisioning challenge layout", nameof(challenge));
        }

        var start = AppleAccountProvisioning.ParseProvStartParams();
        var sourceKey = AppleAccountTables.AdiParamRequestData[988..1004];
        var sourceIv = AppleAccountTables.AdiParamRequestData[1004..1020];
        var selected = AppleAccountProvisioning.TakeSelectorEntropyPublic(selectorRandom);
        var selIn = AppleAccountProvisioning.EncryptProvInputPublic(selected, sourceKey, sourceIv, new byte[16]);
        for (var i = 0; i < selIn.Length; i++)
        {
            selIn[i] ^= start.SelectorInputMask[i % 16];
        }

        var encMat = AppleAccountProvisioning.EncryptProvInputPublic(
            selIn, start.SelectorKey, start.SelectorIv, start.SelectorInputMask);
        var hwDigest = AppleAccountProvisioning.MakeProvisioningHardwareDigest(hwHash, start.Hardware[..256]);
        var hwEnc = AppleAccountCryptoUtil.AesBlockEncrypt(start.Hardware[256..272], hwDigest[..16]);
        var hwTag = new byte[20];
        hwEnc.AsSpan().CopyTo(hwTag);
        hwDigest.AsSpan(16, 4).CopyTo(hwTag.AsSpan(16, 4));

        var startBody = new byte[160];
        BinaryPrimitives.WriteUInt32BigEndian(startBody.AsSpan(0, 4), 32);
        encMat.AsSpan().CopyTo(startBody.AsSpan(4, 32));
        BinaryPrimitives.WriteUInt32BigEndian(startBody.AsSpan(36, 4), 32);
        entropy.SessionRandom.AsSpan().CopyTo(startBody.AsSpan(40, 32));
        hwTag.AsSpan().CopyTo(startBody.AsSpan(72, 20));
        entropy.FirstNonce.AsSpan().CopyTo(startBody.AsSpan(92, 20));
        entropy.SecondNonce.AsSpan().CopyTo(startBody.AsSpan(112, 20));
        BinaryPrimitives.WriteUInt64BigEndian(startBody.AsSpan(132, 8), ulong.MaxValue);
        BinaryPrimitives.WriteUInt32BigEndian(startBody.AsSpan(140, 4), unixSeconds);
        BinaryPrimitives.WriteUInt32BigEndian(startBody.AsSpan(144, 4), 2);
        entropy.Padding.AsSpan().CopyTo(startBody.AsSpan(148, 12));

        var material = AppleAccountProvisioning.DecodeSpimMaterialPublic(challenge[8..248], start.Spim);
        var respKey = AppleAccountProvisioning.DecodeResponseKeyPublic(material, start.ResponseKey);
        var prev = (byte[])nonce.Clone();
        var ct = new byte[144];
        for (var off = 0; off < 144; off += 16)
        {
            var block = new byte[16];
            for (var i = 0; i < 16; i++)
            {
                block[i] = (byte)(prev[i] ^ startBody[off + i]);
            }

            var enc = AppleAccountCryptoUtil.AesBlockEncrypt(respKey, block);
            prev = enc;
            enc.AsSpan().CopyTo(ct.AsSpan(off, 16));
        }

        var digParam = AppleAccountCryptoUtil.AesBlockDecrypt(start.DigestKey, challenge[248..264]);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(ct);
        hash.AppendData(digParam);
        hash.AppendData(start.HashSuffix);
        var tag = hash.GetCurrentHash();

        var packet = new byte[260];
        packet[3] = 4;
        nonce.AsSpan().CopyTo(packet.AsSpan(4, 16));
        packet[23] = 144;
        ct.AsSpan().CopyTo(packet.AsSpan(24, 144));
        tag.AsSpan().CopyTo(packet.AsSpan(168, 32));
        challenge.AsSpan(264, 60).CopyTo(packet.AsSpan(200, 60));

        _challenge = (byte[])challenge.Clone();
        _startBody = startBody;
        _packet = packet;
    }

    /// <summary>Returns the 260-byte clientData packet for amd-finish-provisioning.</summary>
    public byte[] Request() => (byte[])_packet.Clone();

    /// <summary>Decrypts settingInfo (PTM) with the transport key and returns a Store StateBody.</summary>
    public AppleAccountStateBody Finish(byte[] ptm, byte[] trustKey)
    {
        if (trustKey.Length != 16)
        {
            throw new ArgumentException("auth: transport key must be 16 bytes", nameof(trustKey));
        }

        var end = AppleAccountProvisioning.ParseProvEndParams();
        if (!AppleAccountProvisioning.VerifyEndPacketPublic(ptm, end.AuthKey))
        {
            throw new InvalidOperationException("auth: PTM packet framing or authentication is invalid");
        }

        var material = AppleAccountProvisioning.DecodeSpimMaterialPublic(_challenge[8..248], end.Spim);
        var respKey = AppleAccountProvisioning.DecodeResponseKeyPublic(material, end.ResponseKey);
        var inter = AppleAccountCryptoUtil.AesBlockEncrypt(respKey, trustKey);
        var payloadKey = AppleAccountCryptoUtil.AesBlockEncrypt(end.KeyDerivationKey, inter);

        var size = ptm.Length - 55;
        var payload = new byte[size];
        var prev = ptm[4..20];
        for (var off = 0; off < size; off += 16)
        {
            var block = ptm.AsSpan(24 + off, 16).ToArray();
            var plain = AppleAccountCryptoUtil.AesBlockDecrypt(payloadKey, block);
            var count = Math.Min(16, size - off);
            for (var i = 0; i < count; i++)
            {
                payload[off + i] = (byte)(plain[i] ^ prev[i]);
            }

            prev = block;
        }

        if (payload.Length != 320)
        {
            throw new InvalidOperationException(
                $"auth: unsupported store provisioning payload length {payload.Length}");
        }

        if (BinaryPrimitives.ReadUInt32BigEndian(payload.AsSpan(0, 4)) != 272
            || BinaryPrimitives.ReadUInt32BigEndian(payload.AsSpan(276, 4)) != 32)
        {
            throw new InvalidOperationException("auth: unsupported store provisioning payload fields");
        }

        if (!_startBody.AsSpan(40, 32).SequenceEqual(payload.AsSpan(280, 32)))
        {
            throw new InvalidOperationException("auth: store response belongs to a different start session");
        }

        var stateBody = new AppleAccountStateBody
        {
            Profile = AppleAccountStateBody.ProfileStore,
            ProfileData = _startBody[72..132],
            Secondary = payload[4..276],
            EncryptedSeed = _startBody[4..36],
            ExtraData = new byte[8],
        };
        stateBody.Validate();
        return stateBody;
    }
}
