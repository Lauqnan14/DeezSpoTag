// Ported from amcore-hiro-go v1.2.0 account/sap.go.
// SyngUp/amcore-hiro-go commit b7345e4325ddd281b621d4f9f2cde5058dc361b0.
// Modified 2026-12-12: translated from Go to C#. Upstream is licensed under
// the GNU AGPL v3; see LICENSE.amcore-hiro-go.txt in the sibling FairPlay
// directory.

using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace DeezSpoTag.Services.Download.Apple.Account;

/// <summary>Random material for establishing a SAP session.</summary>
public sealed record AppleSapEntropy(byte[] Initial, byte[] Profile, byte[] Certificate);

internal sealed record AppleSapCertificateParams(byte[] Modulus, byte[] Identifier);

internal sealed record AppleSapMaterialFields(byte[][] Small, byte[][] Large, byte[] Final);

internal struct AppleSapKeyStreamState
{
    internal AppleSapKeyStreamState(uint first, uint second, uint third, uint fourth)
    {
        First = first;
        Second = second;
        Third = third;
        Fourth = fourth;
    }

    internal uint First { get; set; }
    internal uint Second { get; set; }
    internal uint Third { get; set; }
    internal uint Fourth { get; set; }
}

/// <summary>Apple SAP handshake material decoding and request signing.</summary>
public static class AppleAccountSap
{
    private const int SapInitialPacketLength = 354;
    private const int SapReplyLength = 1428;
    private const int SapMaterialLength = 1248;
    private const int SapTicketOffset = 1269;
    private const int SapProfileCertLength = 256;
    private const int SapMinBlob = 448;
    private const int SapMaxBlob = 464;

    internal static AppleSapEntropy RandomSapEntropy()
    {
        var initial = AppleFairPlayCryptoFill(104);
        var profile = AppleFairPlayCryptoFill(33);
        var certificate = AppleFairPlayCryptoFill(16);
        for (var i = 0; i < certificate.Length; i++)
        {
            while (certificate[i] == 0)
            {
                certificate[i] = AppleFairPlayCryptoFill(1)[0];
            }
        }

        return new AppleSapEntropy(initial, profile, certificate);
    }

    private static byte[] AppleFairPlayCryptoFill(int count)
        => System.Security.Cryptography.RandomNumberGenerator.GetBytes(count);

    internal static AppleSapCertificateParams ParseSapCertificate(byte[] data)
    {
        if (data.Length < 6 || data[0] != 1)
        {
            throw new ArgumentException("auth: unsupported SAP certificate container", nameof(data));
        }

        var count = (int)data[1];
        if (count == 0 || count > 8)
        {
            throw new ArgumentException("auth: unsupported SAP certificate count", nameof(data));
        }

        var off = 2;
        byte[]? leafDer = null;
        for (var i = 0; i < count; i++)
        {
            if (data.Length - off < 4)
            {
                throw new ArgumentException("auth: truncated SAP certificate length", nameof(data));
            }

            var length = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(off, 4));
            off += 4;
            if (length == 0 || length > data.Length - off)
            {
                throw new ArgumentException("auth: truncated SAP certificate data", nameof(data));
            }

            leafDer = data[off..(off + length)];
            off += length;
        }

        X509Certificate2 cert;
        try
        {
            cert = new X509Certificate2(leafDer!);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new ArgumentException($"auth: parse SAP leaf cert: {ex.Message}", nameof(data), ex);
        }

        using (cert)
        {
            using var rsa = cert.GetRSAPublicKey();
            if (rsa is null || rsa.KeySize != 2048)
            {
                throw new ArgumentException("auth: SAP certificate must be RSA-2048 with e=65537", nameof(data));
            }

            var parameters = rsa.ExportParameters(false);
            var exponent = parameters.Exponent ?? [];
            if (exponent.Length != 3 || exponent[0] != 0x01 || exponent[1] != 0x00 || exponent[2] != 0x01)
            {
                throw new ArgumentException("auth: SAP certificate must be RSA-2048 with e=65537", nameof(data));
            }

            var modulus = new byte[256];
            var modulusBytes = parameters.Modulus ?? [];
            modulusBytes.AsSpan().CopyTo(modulus.AsSpan(256 - modulusBytes.Length));
            // Go's SerialNumber.Bytes() is big-endian magnitude; .NET returns little-endian.
            var serial = cert.GetSerialNumber();
            Array.Reverse(serial);
            var identifier = new byte[8];
            if (serial.Length >= 8)
            {
                serial.AsSpan(0, 8).CopyTo(identifier);
            }
            else
            {
                serial.AsSpan().CopyTo(identifier.AsSpan(8 - serial.Length));
            }

            return new AppleSapCertificateParams(modulus, identifier);
        }
    }

    private static byte[] Mgf1Sha1(byte[] seed, int length)
    {
        var output = new List<byte>(length + 20);
        var counter = 0u;
        while (output.Count < length)
        {
            Span<byte> counterBytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(counterBytes, counter);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            hash.AppendData(seed);
            hash.AppendData(counterBytes);
            output.AddRange(hash.GetCurrentHash());
            counter++;
        }

        return output.GetRange(0, length).ToArray();
    }

    /// <summary>Encodes the initial SAP OAEP (SHA-1 MGF) block.</summary>
    public static byte[] EncodeInitialOaep(byte[] message, byte[] seed)
    {
        if (message.Length > 214 || seed.Length != 20)
        {
            throw new ArgumentException("auth: OAEP expects msg<=214B and seed=20B");
        }

        var labelHash = SHA1.HashData([]);
        var db = new byte[235];
        labelHash.AsSpan().CopyTo(db);
        db[db.Length - message.Length - 1] = 1;
        message.AsSpan().CopyTo(db.AsSpan(db.Length - message.Length));

        var dbMask = Mgf1Sha1(seed, db.Length);
        for (var i = 0; i < db.Length; i++)
        {
            db[i] ^= dbMask[i];
        }

        var seedMask = Mgf1Sha1(db, 20);
        var output = new byte[256];
        for (var i = 0; i < 20; i++)
        {
            output[1 + i] = (byte)(seed[i] ^ seedMask[i]);
        }

        db.AsSpan().CopyTo(output.AsSpan(21));
        return output;
    }

    internal static byte[] RsaPublicRaw(byte[] block, byte[] modulus)
    {
        var m = new BigInteger(block, isUnsigned: true, isBigEndian: true);
        var n = new BigInteger(modulus, isUnsigned: true, isBigEndian: true);
        if (m >= n)
        {
            throw new ArgumentException("auth: RSA input >= modulus");
        }

        var c = BigInteger.ModPow(m, 65537, n);
        var output = new byte[modulus.Length];
        var cBytes = c.ToByteArray(isUnsigned: true, isBigEndian: true);
        cBytes.AsSpan().CopyTo(output.AsSpan(output.Length - cBytes.Length));
        return output;
    }

    /// <summary>Encrypts the 48-byte SAP initial payload with CBC-style block chaining.</summary>
    public static byte[] EncryptInitialPayload(
        byte[] loaderKey, byte[] payloadNonce, byte[] padding, byte[] transportKey, byte[] iv, uint deviceType)
    {
        var plain = new byte[48];
        plain[0] = 2;
        BinaryPrimitives.WriteUInt32BigEndian(plain.AsSpan(1, 4), deviceType);
        loaderKey.AsSpan().CopyTo(plain.AsSpan(5, 16));
        payloadNonce.AsSpan().CopyTo(plain.AsSpan(21, 16));
        padding.AsSpan().CopyTo(plain.AsSpan(37, 11));

        var prev = (byte[])iv.Clone();
        var ciphertext = new byte[48];
        for (var off = 0; off < 48; off += 16)
        {
            var block = new byte[16];
            for (var i = 0; i < 16; i++)
            {
                block[i] = (byte)(plain[off + i] ^ prev[i]);
            }

            var enc = AppleAccountCryptoUtil.AesBlockEncrypt(transportKey, block);
            prev = enc;
            enc.AsSpan().CopyTo(ciphertext.AsSpan(off, 16));
        }

        return ciphertext;
    }

    internal static byte[] AssembleInitialRequest(byte[] keyId, byte[] rsaBlock, byte[] iv, byte[] encrypted, byte[] authKey)
    {
        var packet = new byte[SapInitialPacketLength];
        packet[0] = 1;
        packet[1] = 8;
        keyId.AsSpan().CopyTo(packet.AsSpan(2, 8));
        rsaBlock.AsSpan().CopyTo(packet.AsSpan(10, 256));
        iv.AsSpan().CopyTo(packet.AsSpan(266, 16));
        packet[285] = 48;
        encrypted.AsSpan().CopyTo(packet.AsSpan(286, 48));
        using var hmac = new System.Security.Cryptography.HMACSHA1(authKey);
        var mac = hmac.ComputeHash(encrypted);
        mac.AsSpan().CopyTo(packet.AsSpan(334, 20));
        return packet;
    }

    internal static (byte Value, AppleSapKeyStreamState State) DecodeKeyStreamByte(
        AppleSapKeyStreamState state, byte value)
    {
        unchecked
        {
            var (a, b, c, d) = (state.First, state.Second, state.Third, state.Fourth);
            var mixed = a + (uint)value * AppleAccountTables.SapKeyStreamCoeffs[0] + AppleAccountTables.SapKeyStreamCoeffs[1];
            var reduced = mixed ^ (mixed % 257);
            var combined = reduced + b - c;
            var fb = (combined ^ d) + AppleAccountTables.SapKeyStreamCoeffs[2];
            var first = (b + fb + c - (d ^ fb)) ^ AppleAccountTables.SapKeyStreamCoeffs[3];
            var output = (byte)(value ^ (byte)a);
            return (output, new AppleSapKeyStreamState(
                first,
                (b + fb) ^ first,
                (c ^ fb) - first,
                (d ^ fb) - first));
        }
    }

    internal static byte[] DecodeSapKeyMaterial(
        byte[] data, byte[] loaderKey, byte[] iv, byte[] inputMask, byte[] outputMask)
    {
        if (data.Length != SapMaterialLength)
        {
            throw new ArgumentException(
                $"auth: expected {SapMaterialLength}B SAP key material, got {data.Length}", nameof(data));
        }

        var initialState = new AppleSapKeyStreamState(
            AppleAccountTables.SapInitialKeyStream[0],
            AppleAccountTables.SapInitialKeyStream[1],
            AppleAccountTables.SapInitialKeyStream[2],
            AppleAccountTables.SapInitialKeyStream[3]);
        var state = initialState;
        var staged = new byte[SapMaterialLength];
        for (var i = 0; i < data.Length; i++)
        {
            var unmasked = (byte)(data[i] ^ AppleAccountTables.SapKeyMaterialMask[i % AppleAccountTables.SapKeyMaterialMask.Length]);
            (staged[i], state) = DecodeKeyStreamByte(state, unmasked);
        }

        state = initialState;
        var prev = (byte[])iv.Clone();
        var output = new byte[SapMaterialLength];
        for (var off = 0; off < SapMaterialLength; off += 16)
        {
            var ct = new byte[16];
            for (var i = 0; i < 16; i++)
            {
                var dec = (byte)(staged[off + i] ^ (byte)state.First);
                (_, state) = DecodeKeyStreamByte(state, dec);
                ct[i] = (byte)(dec ^ inputMask[i]);
            }

            var plain = AppleAccountCryptoUtil.AesBlockDecrypt(loaderKey, ct);
            for (var i = 0; i < 16; i++)
            {
                output[off + i] = (byte)(plain[i] ^ prev[i] ^ outputMask[i]);
            }

            prev = ct;
        }

        return output;
    }

    internal static AppleSapMaterialFields ParseSapMaterialFields(byte[] material, byte[] posMask)
    {
        var offset = 0;
        byte ReadByte()
        {
            var value = (byte)(material[offset] ^ posMask[offset % 16]);
            offset++;
            return value;
        }

        byte[] ReadField(int want)
        {
            if (offset + 4 > material.Length)
            {
                throw new ArgumentException("auth: truncated SAP material field");
            }

            uint length = 0;
            for (var i = 0; i < 4; i++)
            {
                length = (length << 8) | ReadByte();
            }

            if ((int)length != want || offset + want > material.Length)
            {
                throw new ArgumentException($"auth: unexpected SAP material field length {length} (want {want})");
            }

            var buffer = new byte[want];
            for (var i = 0; i < want; i++)
            {
                buffer[i] = ReadByte();
            }

            return buffer;
        }

        var small = new byte[3][];
        for (var i = 0; i < 3; i++)
        {
            small[i] = ReadField(16);
        }

        var large = new byte[2][];
        for (var i = 0; i < 2; i++)
        {
            large[i] = ReadField(576);
        }

        var final = ReadField(16);
        while (offset < material.Length)
        {
            if (ReadByte() != 0)
            {
                throw new InvalidOperationException("auth: SAP material tail is not zero padded");
            }
        }

        return new AppleSapMaterialFields(small, large, final);
    }

    private static byte[] SapMixColumns16(byte[] block)
    {
        var output = new byte[16];
        for (var baseOffset = 0; baseOffset < 16; baseOffset += 4)
        {
            for (var row = 0; row < 4; row++)
            {
                output[baseOffset + row] = (byte)(
                    AppleAccountCryptoUtil.AesMultiply(block[baseOffset + row], 2)
                    ^ AppleAccountCryptoUtil.AesMultiply(block[baseOffset + ((row + 1) % 4)], 3)
                    ^ block[baseOffset + ((row + 2) % 4)]
                    ^ block[baseOffset + ((row + 3) % 4)]);
            }
        }

        return output;
    }

    internal static byte[] RecoverSapMacKey(byte[] field)
    {
        if (field.Length != 576)
        {
            throw new ArgumentException("auth: expected 576B SAP MAC field", nameof(field));
        }

        var prog = new int[16, 11];
        for (var idx = 0; idx < 44; idx++)
        {
            var src = 224 + idx;
            if (idx >= 32)
            {
                src = 192 + idx - 32;
            }

            var val = field[src] ^ field[48 + (idx % 16)];
            var divBase = (idx / 16) * 4;
            for (var digit = 0; digit < 4; digit++)
            {
                var div = (int)AppleAccountTables.SapMacDivisors[divBase + digit];
                prog[4 * (idx % 4) + digit, idx / 4] = AppleAccountTables.SapMacWidths[(val % div) & 3];
            }
        }

        var seed = (field[193] ^ field[49]) & 15;
        for (var col = 0; col < 11; col++)
        {
            var cost = 0;
            for (var row = 0; row < 16; row++)
            {
                cost += prog[row, col];
            }

            var adjustRow = seed;
            while (cost > 32)
            {
                cost -= prog[adjustRow, col] - 1;
                prog[adjustRow, col] = 1;
                adjustRow = (adjustRow + 5) & 15;
            }
        }

        var pairMasks = AppleAccountTables.SapDecoderConstants.AsSpan(596, 2304);
        var pool = new byte[576];
        for (var stage = 0; stage < 9; stage++)
        {
            var cursor = 0;
            for (var row = 0; row < 16; row++)
            {
                var width = prog[row, stage + 1];
                byte val = 0x66;
                for (var b = 0; b < width; b++)
                {
                    val ^= field[AppleAccountTables.SapPairSources[stage] + cursor + b];
                    val ^= pairMasks[256 * stage + 16 * row + ((cursor + b) & 15)];
                }

                pool[AppleAccountTables.SapPairOutputs[stage] + 2 * AppleAccountTables.SapPairPermutation[row] + 1] = val;
                cursor += width;
            }
        }

        var wordBias = AppleAccountTables.SapDecoderConstants.AsSpan(48, 4);
        var words = new byte[144];
        for (var r = 0; r < 9; r++)
        {
            for (var w = 0; w < 4; w++)
            {
                var srcBase = AppleAccountTables.SapMacRawSources[r * 4 + w];
                for (var b = 0; b < 4; b++)
                {
                    words[16 * r + 4 * w + b] = (byte)(
                        field[srcBase + b] ^ field[208 + 4 * ((r + w) % 4) + b] ^ wordBias[b]);
                }
            }
        }

        var observed = new byte[8][];
        for (var i = 0; i < 8; i++)
        {
            observed[i] = new byte[4];
        }

        var roundCursor = 52;
        for (var r = 0; r < 8; r++)
        {
            var wordCols = new byte[4][];
            for (var i = 0; i < 4; i++)
            {
                wordCols[i] = AppleAccountTables.SapDecoderConstants[roundCursor..(roundCursor + 8)];
                roundCursor += 8;
            }

            var pairCols = new byte[4][];
            for (var i = 0; i < 4; i++)
            {
                pairCols[i] = AppleAccountTables.SapDecoderConstants[roundCursor..(roundCursor + 8)];
                roundCursor += 8;
            }

            var constant = AppleAccountTables.SapDecoderConstants[roundCursor..(roundCursor + 4)];
            roundCursor += 4;

            var trans = new byte[16];
            for (var b = 0; b < 4; b++)
            {
                trans[b] = AppleAccountCryptoUtil.ApplyLinear(wordCols[b], words[16 * (8 - r) + 4 + b]);
            }

            var mixed = SapMixColumns16(trans);
            for (var b = 0; b < 4; b++)
            {
                observed[r][b] = (byte)(mixed[b] ^ constant[b]);
            }

            for (var j = 0; j < 4; j++)
            {
                var addr = AppleAccountTables.SapMacOffsets[r] + 2 * AppleAccountTables.SapMacPairs[j];
                var total = unchecked((byte)(pool[addr] + pool[addr + 1]));
                observed[r][AppleAccountTables.SapMacRows[j]] ^= AppleAccountCryptoUtil.ApplyLinear(pairCols[j], total);
            }
        }

        var second = new byte[10][];
        for (var i = 0; i < 10; i++)
        {
            second[i] = new byte[4];
        }

        for (var i = 0; i < 8; i++)
        {
            second[9 - i] = observed[i];
        }

        var first = new byte[10][];
        for (var i = 0; i < 10; i++)
        {
            first[i] = new byte[4];
        }

        for (var r = 3; r < 10; r++)
        {
            for (var b = 0; b < 4; b++)
            {
                first[r][b] = (byte)(second[r][b] ^ second[r - 1][b]);
            }
        }

        byte[] LastWord(int r)
        {
            return
            [
                AppleAccountTables.SapAesInvSBox[first[r + 1][3] ^ first[r][3]],
                AppleAccountTables.SapAesInvSBox[(byte)(first[r + 1][0] ^ first[r][0] ^ AppleAccountTables.SapMacRcon[r + 1])],
                AppleAccountTables.SapAesInvSBox[(byte)(first[r + 1][1] ^ first[r][1])],
                AppleAccountTables.SapAesInvSBox[(byte)(first[r + 1][2] ^ first[r][2])],
            ];
        }

        var last3 = LastWord(3);
        var last4 = LastWord(4);
        var current = new byte[16];
        for (var b = 0; b < 4; b++)
        {
            current[b] = first[4][b];
            current[4 + b] = second[4][b];
            current[8 + b] = (byte)(last4[b] ^ last3[b]);
            current[12 + b] = last4[b];
        }

        for (var r = 4; r >= 1; r--)
        {
            var prev = new byte[16];
            for (var b = 4; b < 16; b++)
            {
                prev[b] = (byte)(current[b] ^ current[b - 4]);
            }

            var trans = new[]
            {
                (byte)(AppleAccountTables.SapAesSBox[prev[13]] ^ AppleAccountTables.SapMacRcon[r]),
                AppleAccountTables.SapAesSBox[prev[14]],
                AppleAccountTables.SapAesSBox[prev[15]],
                AppleAccountTables.SapAesSBox[prev[12]],
            };
            for (var b = 0; b < 4; b++)
            {
                prev[b] = (byte)(current[b] ^ trans[b]);
            }

            current = prev;
        }

        var schedule = AppleAccountCryptoUtil.ExpandAes128Key(current);
        for (var i = 0; i < 8; i++)
        {
            for (var b = 0; b < 4; b++)
            {
                if (observed[i][b] != schedule[9 - i][4 + b])
                {
                    throw new InvalidOperationException("auth: SAP material does not form valid AES-128 key schedule");
                }
            }
        }

        return current;
    }

    internal static byte[] MakeSapSessionBlob(
        byte[] cert256, byte[] profileInfo, byte[] profileKey, byte[] serverTicket, uint deviceType)
    {
        if (cert256.Length != SapProfileCertLength
            || profileInfo.Length is < 16 or > 32
            || profileKey.Length != 16
            || serverTicket.Length != 159)
        {
            throw new ArgumentException("auth: invalid SAP session blob inputs");
        }

        var size = (432 + profileInfo.Length + 15) & ~15;
        var output = new byte[size];
        var cursor = 0;
        void PutU32(uint value)
        {
            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(cursor, 4), value);
            cursor += 4;
        }

        void PutBytes(ReadOnlySpan<byte> bytes)
        {
            bytes.CopyTo(output.AsSpan(cursor, bytes.Length));
            cursor += bytes.Length;
        }

        output[cursor++] = 3;
        PutU32(deviceType);
        PutU32((uint)cert256.Length);
        PutBytes(cert256);
        PutU32((uint)profileInfo.Length);
        PutBytes(AppleAccountCryptoUtil.AesBlockEncrypt(profileKey, profileInfo[..16]));
        PutBytes(profileInfo[16..]);
        PutU32((uint)serverTicket.Length);
        PutBytes(serverTicket);
        return output;
    }

    /// <summary>Computes a SAP request signature from raw session material.</summary>
    public static byte[] SignSapRequest(byte[] sessionKey, byte[] nonce, byte[] sessionBlob, byte[] body)
    {
        if (sessionKey.Length != 16 || nonce.Length != 16)
        {
            throw new ArgumentException("auth: SAP session key and nonce must be 16 bytes");
        }

        if (sessionBlob.Length is not (SapMinBlob or SapMaxBlob))
        {
            throw new ArgumentException("auth: unsupported SAP session blob length", nameof(sessionBlob));
        }

        if (body.Length > 1 << 20)
        {
            throw new ArgumentException("auth: SAP request body too large", nameof(body));
        }

        byte[] hash;
        using (var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1))
        {
            sha1.AppendData(sessionBlob);
            sha1.AppendData(body);
            hash = sha1.GetCurrentHash();
        }

        var msg = new byte[32];
        hash.AsSpan().CopyTo(msg);

        var prev = (byte[])nonce.Clone();
        for (var off = 0; off < 32; off += 16)
        {
            var block = new byte[16];
            for (var i = 0; i < 16; i++)
            {
                block[i] = (byte)(prev[i] ^ msg[off + i]);
            }

            prev = AppleAccountCryptoUtil.AesBlockDecrypt(sessionKey, block);
        }

        using var output = new MemoryStream(1 + 16 + 16 + 4 + sessionBlob.Length);
        output.WriteByte(2);
        output.Write(nonce);
        output.Write(prev);
        Span<byte> lengthBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(lengthBytes, (uint)sessionBlob.Length);
        output.Write(lengthBytes);
        output.Write(sessionBlob);
        return output.ToArray();
    }

    internal static AppleSapSession NewSapSession(byte[] certContainer, AppleSapEntropy? entropy, uint deviceType)
        => new(certContainer, entropy, deviceType);
}

/// <summary>FairPlay SAP handshake session and X-Apple-ActionSignature generation.</summary>
public sealed class AppleSapSession
{
    private readonly uint _deviceType;
    private readonly byte[] _loader;
    private readonly byte[] _setupNonce;
    private readonly byte[] _profile;
    private readonly byte[] _certificate;
    private readonly byte[] _request;
    private readonly byte[] _identifier;
    private byte[]? _macKey;
    private byte[]? _blob;

    public AppleSapSession(byte[] certContainer, AppleSapEntropy? entropy, uint deviceType = 66)
    {
        if (deviceType == 0)
        {
            deviceType = 66;
        }

        var ent = entropy ?? AppleAccountSap.RandomSapEntropy();
        if (ent.Initial.Length != 104 || ent.Profile.Length != 33)
        {
            throw new ArgumentException("auth: invalid SAP entropy lengths", nameof(entropy));
        }

        var parameters = AppleAccountSap.ParseSapCertificate(certContainer);
        _loader = ent.Initial[56..72];
        _setupNonce = ent.Initial[72..88];
        var profileLength = 16 + (ent.Profile[32] % 17);
        _profile = ent.Profile[..profileLength];
        _certificate = new byte[256];
        for (var i = 0; i < _certificate.Length; i++)
        {
            _certificate[i] = AppleAccountTables.SapProfilePattern[i % AppleAccountTables.SapProfilePattern.Length];
        }

        var oaep = AppleAccountSap.EncodeInitialOaep(ent.Initial[..36], ent.Initial[36..56]);
        var rsaBlock = AppleAccountSap.RsaPublicRaw(oaep, parameters.Modulus);
        var ciphertext = AppleAccountSap.EncryptInitialPayload(
            _loader, _setupNonce, AppleAccountTables.SapPayloadPadding, ent.Initial[..16], ent.Initial[88..104], deviceType);
        _request = AppleAccountSap.AssembleInitialRequest(
            parameters.Identifier, rsaBlock, ent.Initial[88..104], ciphertext, ent.Initial[16..36]);
        _deviceType = deviceType;
        _identifier = parameters.Identifier;
    }

    private AppleSapSession()
    {
        _deviceType = 66;
        _loader = [];
        _setupNonce = [];
        _profile = [];
        _certificate = [];
        _request = [];
        _identifier = [];
    }

    /// <summary>Creates an already-established session (test support, mirroring upstream unit tests).</summary>
    public static AppleSapSession CreateReadyForTests(byte[] macKey, byte[] blob)
    {
        var session = new AppleSapSession
        {
            _macKey = macKey,
            _blob = blob,
        };
        return session;
    }

    /// <summary>Returns the 354-byte initial sign-sap-setup-buffer payload.</summary>
    public byte[] Request() => (byte[])_request.Clone();

    /// <summary>Reports whether Finish has succeeded and Sign can be called.</summary>
    public bool Ready() => _blob is { Length: > 0 };

    /// <summary>Completes the SAP handshake with the 1428-byte sign-sap-setup reply.</summary>
    public void Finish(byte[] reply)
    {
        if (Ready())
        {
            throw new InvalidOperationException("auth: SAP session already established");
        }

        if (reply.Length != 1428 || reply[0] != 2 || reply[17] != 0 || reply[18] != 0 || reply[19] != 4 || reply[20] != 0xE0)
        {
            throw new ArgumentException("auth: unsupported SAP setup reply framing", nameof(reply));
        }

        var logical = AppleAccountSap.DecodeSapKeyMaterial(
            reply.AsSpan(21, 1248).ToArray(),
            _loader,
            reply[1..17],
            AppleAccountTables.SapDecoderConstants[..16],
            AppleAccountTables.SapDecoderConstants[16..32]);
        var fields = AppleAccountSap.ParseSapMaterialFields(logical, AppleAccountTables.SapDecoderConstants[32..48]);
        if (!CryptographicOperations.FixedTimeEquals(fields.Final, _setupNonce))
        {
            throw new InvalidOperationException("auth: SAP reply does not match setup nonce");
        }

        var macKey = AppleAccountSap.RecoverSapMacKey(fields.Large[1]);
        var blob = AppleAccountSap.MakeSapSessionBlob(
            _certificate, _profile, fields.Small[2], reply[1269..], _deviceType);
        _macKey = macKey;
        _blob = blob;
    }

    /// <summary>Computes the raw X-Apple-ActionSignature bytes for a body.</summary>
    public byte[] Sign(byte[] body)
    {
        var nonce = RandomNumberGenerator.GetBytes(16);
        return SignWithNonce(body, nonce);
    }

    /// <summary>Computes the deterministic signature for a body and 16-byte nonce.</summary>
    public byte[] SignWithNonce(byte[] body, byte[] nonce)
    {
        if (!Ready())
        {
            throw new InvalidOperationException("auth: SAP session not established");
        }

        return AppleAccountSap.SignSapRequest(_macKey!, nonce, _blob!, body);
    }

    /// <summary>Returns base64(Sign(body)).</summary>
    public string Base64Sign(byte[] body) => Convert.ToBase64String(Sign(body));
}
