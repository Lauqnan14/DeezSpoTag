// Ported from amcore-hiro-go v1.2.0 account/adi.go.
// SyngUp/amcore-hiro-go commit b7345e4325ddd281b621d4f9f2cde5058dc361b0.
// Modified 2026-12-12: translated from Go to C#. Upstream is licensed under
// the GNU AGPL v3; see LICENSE.amcore-hiro-go.txt in the sibling FairPlay
// directory.

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace DeezSpoTag.Services.Download.Apple.Account;

/// <summary>ADI profile state persisted inside the device profile JSON.</summary>
public sealed class AppleAccountStateBody
{
    public const ulong ProfileStore = ulong.MaxValue;

    private static readonly uint[] CounterModuli = AppleAccountCryptoUtil.XorshiftDecode32(
        [0xBFD6E222, 0xAB5D4239, 0x854D91DA, 0xBDB8F5EE], 0x3C0D2741);
    private static readonly byte[] StoreWordMask = AppleAccountCryptoUtil.XorshiftDecode8(
        [0x7E, 0x20, 0xB9, 0x8B], 0xC84575C4);

    public ulong Profile { get; set; }
    public byte[] ProfileData { get; set; } = [];
    public byte[] Secondary { get; set; } = [];
    public byte[] EncryptedSeed { get; set; } = [];
    public byte[] ExtraData { get; set; } = [];
    public int? Option { get; set; }

    public void Validate()
    {
        if (Profile != ProfileStore)
        {
            throw new ArgumentException($"auth: unsupported ADI profile 0x{Profile:x}");
        }

        if (Secondary.Length != 272)
        {
            throw new ArgumentException($"auth: store profile requires 272-byte secondary, got {Secondary.Length}");
        }

        if (ProfileData.Length != 60)
        {
            throw new ArgumentException($"auth: profile_data must be 60 bytes, got {ProfileData.Length}");
        }

        if (EncryptedSeed.Length != 32)
        {
            throw new ArgumentException($"auth: encrypted_seed must be 32 bytes, got {EncryptedSeed.Length}");
        }

        if (ExtraData.Length != 8)
        {
            throw new ArgumentException($"auth: extra_data must be 8 bytes, got {ExtraData.Length}");
        }
    }

    public AppleAccountStateBodyJson ToJson() => new()
    {
        Profile = Profile,
        ProfileData = Convert.ToHexString(ProfileData).ToLowerInvariant(),
        Secondary = Convert.ToHexString(Secondary).ToLowerInvariant(),
        EncryptedSeed = Convert.ToHexString(EncryptedSeed).ToLowerInvariant(),
        ExtraData = Convert.ToHexString(ExtraData).ToLowerInvariant(),
        Option = Option,
    };

    public static AppleAccountStateBody FromJson(AppleAccountStateBodyJson json)
    {
        var body = new AppleAccountStateBody
        {
            Profile = json.Profile,
            ProfileData = DecodeHex(json.ProfileData, "profile_data"),
            Secondary = DecodeHex(json.Secondary, "secondary"),
            EncryptedSeed = DecodeHex(json.EncryptedSeed, "encrypted_seed"),
            ExtraData = DecodeHex(json.ExtraData, "extra_data"),
            Option = json.Option,
        };
        body.Validate();
        return body;
    }

    private static byte[] DecodeHex(string? hex, string field)
    {
        try
        {
            return Convert.FromHexString(hex ?? string.Empty);
        }
        catch (FormatException ex)
        {
            throw new ArgumentException($"auth: decode {field}: {ex.Message}", ex);
        }
    }

    /// <summary>Decrypts the 32-byte ADI seed from EncryptedSeed.</summary>
    public byte[] Seed()
    {
        var cipher = AppleAccountParameters.GetStateParams().SeedCipher;
        return DecodeStateSeed(EncryptedSeed, cipher.Key, cipher.Iv);
    }

    internal static byte[] DecodeStateSeed(byte[] ciphertext, byte[] key, byte[] iv)
    {
        if (ciphertext.Length != 32)
        {
            throw new ArgumentException($"auth: encrypted seed must be 32 bytes, got {ciphertext.Length}");
        }

        var prev = (byte[])iv.Clone();
        var output = new byte[32];
        for (var off = 0; off < 32; off += 16)
        {
            var block = ciphertext[off..(off + 16)];
            var plain = AppleAccountCryptoUtil.AesBlockDecrypt(key, block);
            for (var i = 0; i < 16; i++)
            {
                output[off + i] = (byte)(plain[i] ^ prev[i]);
            }

            prev = block;
        }

        return output;
    }

    private static byte[] ExpandArithmeticDigest(ReadOnlySpan<byte> digest)
    {
        var output = new byte[64];
        var n = digest.Length;
        for (var i = 0; i < 64; i++)
        {
            var left = (5 * i + 7) % n;
            var right = (5 * i * i + 9) % n;
            output[i] = (byte)(digest[left] ^ unchecked((byte)(digest[right] + 42)));
        }

        return output;
    }

    private static byte[] StoreCounterMessage(byte[] seed, uint counter)
    {
        var msg = new byte[55];
        unchecked
        {
            for (var i = 0; i < CounterModuli.Length; i++)
            {
                var rem = counter % CounterModuli[i];
                msg[i * 2] = (byte)(rem >> 8);
                msg[i * 2 + 1] = (byte)rem;
            }

            var rolling = 0x6B532D89u;
            for (var i = 0; i < seed.Length * 3; i++)
            {
                var dst = (i + 7) % 55;
                var mixed = (byte)(((rolling ^ 0x1A) & 0xFF) + seed[(i * 2 + 1) % seed.Length]);
                msg[dst] ^= mixed;
                rolling ^= msg[dst] * 0x5D809044u;
            }
        }

        return msg;
    }

    private static byte[] ComputeOtpMac(IReadOnlyList<byte[]> hashes, byte[] deviceKey)
    {
        if (deviceKey.Length != 16)
        {
            throw new ArgumentException("auth: device key must be 16 bytes", nameof(deviceKey));
        }

        var state = new byte[16];
        foreach (var digest in hashes)
        {
            for (var off = 0; off < 32; off += 16)
            {
                for (var i = 0; i < 16; i++)
                {
                    state[i] ^= digest[off + i];
                }

                state = AppleAccountCryptoUtil.AesBlockEncrypt(deviceKey, state);
            }
        }

        return state;
    }

    internal static uint TimeCounter(long unixSeconds)
    {
        if (unixSeconds < 0 || (ulong)(unixSeconds / 30) > 0xFFFFFFFFUL)
        {
            throw new ArgumentException("auth: time outside OTP counter range", nameof(unixSeconds));
        }

        return (uint)(unixSeconds / 30);
    }

    internal static string StoreOtpHeader(byte[] payload)
    {
        var buffer = new byte[8 + payload.Length];
        buffer.AsSpan(0, 8).Clear();
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(0, 4), 4);
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(4, 4), 16);
        payload.AsSpan().CopyTo(buffer.AsSpan(8));
        return Convert.ToBase64String(buffer);
    }

    internal static string MachineIdHeader(byte[] machineId) => Convert.ToBase64String(machineId);

    private static uint[] ArithmeticHashRound(uint[] st, uint msg, uint constant)
    {
        unchecked
        {
            var (a, b, c, d, e, f, g, h) = (st[0], st[1], st[2], st[3], st[4], st[5], st[6], st[7]);
            var first = h + RotR(e, 25) + (RotR(e, 6) ^ RotR(e, 11)) + 2 * g + e + (f ^ e) + msg + constant;
            var second = c - a - (a ^ c) + 2 * b + RotR(a, 2) - RotR(a, 13) - RotR(a, 22);
            return [first + second, a, b, c, d + first, e, f, g];
        }
    }

    private static uint RotR(uint value, uint count) => AppleAccountCryptoUtil.RotR32(value, count);

    private static uint[] ArithmeticHashCompress(uint[] initState, ReadOnlySpan<byte> block)
    {
        var words = new uint[64];
        for (var i = 0; i < 16; i++)
        {
            words[i] = BinaryPrimitives.ReadUInt32BigEndian(block.Slice(i * 4, 4));
        }

        unchecked
        {
            for (var i = 16; i < 64; i++)
            {
                var fifteen = words[i - 15];
                var two = words[i - 2];
                var first = RotR(fifteen, 7) + RotR(fifteen, 18) - (fifteen >> 3);
                var second = RotR(two, 17) - RotR(two, 19) - (two >> 10);
                words[i] = words[i - 7] - words[i - 16] + (first ^ second);
            }
        }

        var st = (uint[])initState.Clone();
        for (var i = 0; i < 64; i++)
        {
            st = ArithmeticHashRound(st, words[i], AppleAccountTables.ArithHashRoundConsts[i]);
        }

        unchecked
        {
            return
            [
                st[0] - initState[0],
                st[1] - initState[1],
                st[2] - initState[2],
                st[3] + initState[3],
                st[4] - initState[4],
                st[5] + initState[5],
                st[6] ^ initState[6],
                st[7] ^ initState[7],
            ];
        }
    }

    public static byte[] ArithmeticHash(ReadOnlySpan<byte> message)
    {
        var st = (uint[])AppleAccountTables.ArithHashInitial.Clone();
        var complete = message.Length - (message.Length % 64);
        for (var off = 0; off < complete; off += 64)
        {
            st = ArithmeticHashCompress(st, message.Slice(off, 64));
        }

        Span<byte> tail = stackalloc byte[128];
        tail.Clear();
        var rem = message.Length - complete;
        message.Slice(complete, rem).CopyTo(tail);
        tail[rem] = 0x80;
        var padded = rem >= 56 ? 128 : 64;
        BinaryPrimitives.WriteUInt64BigEndian(tail.Slice(padded - 8, 8), (ulong)message.Length * 8);
        for (var off = 0; off < padded; off += 64)
        {
            st = ArithmeticHashCompress(st, tail.Slice(off, 64));
        }

        var output = new byte[32];
        for (var i = 0; i < st.Length; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(i * 4, 4), st[i]);
        }

        return output;
    }

    public static byte[] DecodeStoreSecondary(byte[] ciphertext)
    {
        if (ciphertext.Length == 0 || ciphertext.Length % 16 != 0)
        {
            throw new ArgumentException("auth: store secondary must be complete AES blocks", nameof(ciphertext));
        }

        var cipher = AppleAccountParameters.GetStoreParams().SecondaryCipher;
        var prev = cipher.Iv;
        var output = new byte[ciphertext.Length];
        for (var off = 0; off < ciphertext.Length; off += 16)
        {
            var block = ciphertext[off..(off + 16)];
            var plain = AppleAccountCryptoUtil.AesBlockDecrypt(cipher.Key, block);
            for (var i = 0; i < 16; i++)
            {
                var val = (byte)(plain[i] ^ prev[i] ^ cipher.Whitening[i]);
                output[off + (i ^ 3)] = cipher.Apply(i, val);
            }

            prev = block;
        }

        return output;
    }

    public static byte[] DecodeStoreDeviceKey(byte[] decodedSecondary)
    {
        if (decodedSecondary.Length != 272)
        {
            throw new ArgumentException(
                $"auth: expected 272-byte store secondary, got {decodedSecondary.Length}", nameof(decodedSecondary));
        }

        var parameters = decodedSecondary[208..272];
        var bases = new byte[8][];
        var codecs = AppleAccountTables.StoreMatrixCodecs;
        for (var idx = 0; idx < codecs.Length; idx++)
        {
            var codec = codecs[idx];
            var basis = (byte[])codec.BasisOffset.Clone();
            foreach (var col in codec.Columns)
            {
                var img = AppleAccountCryptoUtil.ApplyLinear(col.ColumnMap, parameters[col.SourceByte]);
                for (var bit = 0; bit < 8; bit++)
                {
                    if (((col.RowMask >> bit) & 1) != 0)
                    {
                        basis[bit] ^= img;
                    }
                }
            }

            bases[idx] = basis;
        }

        var finalRk = new byte[16];
        for (var i = 0; i < 16; i++)
        {
            var pos = 160 + i;
            var encoded = (byte)(
                decodedSecondary[pos]
                ^ decodedSecondary[176 + (pos % 32)]
                ^ StoreWordMask[i % 4]
                ^ AppleAccountTables.AdiEncodedKeyOffsets[i]);
            var inter = AppleAccountCryptoUtil.ApplyLinear(bases[i % 4], encoded);
            finalRk[i ^ 3] = (byte)(
                AppleAccountCryptoUtil.ApplyLinear(
                    AppleAccountTables.StoreKeyOutputMaps.AsSpan(8 * (i % 4), 8), inter)
                ^ AppleAccountTables.AdiDecodedKeyOffsets[i]);
        }

        return AppleAccountCryptoUtil.RecoverAes128Key(finalRk);
    }

    public static byte[] GenerateStoreOtp(byte[] seed, uint counter, byte[] deviceKey)
    {
        var seedHash = ArithmeticHash(seed);
        var expanded = ExpandArithmeticDigest(seedHash);
        var counterMessage = StoreCounterMessage(seed, counter);
        byte[][] hashes = [seedHash, ArithmeticHash(expanded), ArithmeticHash(counterMessage)];
        return ComputeOtpMac(hashes, deviceKey);
    }
}

public sealed class AppleAccountStateBodyJson
{
    [JsonPropertyName("profile")]
    public ulong Profile { get; set; }

    [JsonPropertyName("profile_data")]
    public string ProfileData { get; set; } = string.Empty;

    [JsonPropertyName("secondary")]
    public string Secondary { get; set; } = string.Empty;

    [JsonPropertyName("encrypted_seed")]
    public string EncryptedSeed { get; set; } = string.Empty;

    [JsonPropertyName("extra_data")]
    public string ExtraData { get; set; } = string.Empty;

    [JsonPropertyName("option")]
    public int? Option { get; set; }
}
