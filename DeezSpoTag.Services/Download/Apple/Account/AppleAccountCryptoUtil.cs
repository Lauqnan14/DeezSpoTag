// Ported from amcore-hiro-go v1.2.0 account/aes_util.go.
// SyngUp/amcore-hiro-go commit b7345e4325ddd281b621d4f9f2cde5058dc361b0.
// Modified 2026-12-12: translated from Go to C#. Upstream is licensed under
// the GNU AGPL v3; see LICENSE.amcore-hiro-go.txt in the sibling FairPlay
// directory.

using DeezSpoTag.Services.Download.Apple.FairPlay;

namespace DeezSpoTag.Services.Download.Apple.Account;

/// <summary>AES field arithmetic and key-schedule helpers used by ADI/SAP.</summary>
internal static class AppleAccountCryptoUtil
{
    private static readonly byte[] AesRcon = [0x01, 0x02, 0x04, 0x08, 0x10, 0x20, 0x40, 0x80, 0x1B, 0x36];
    private static readonly byte[] AesSBox = new byte[256];
    private static readonly byte[] AesInvSBox = new byte[256];

    static AppleAccountCryptoUtil()
    {
        for (var i = 0; i < 256; i++)
        {
            var s = AesSubstitute((byte)i);
            AesSBox[i] = s;
            AesInvSBox[s] = (byte)i;
        }
    }

    internal static byte AesMultiply(byte left, byte right)
    {
        byte result = 0;
        unchecked
        {
            while (right != 0)
            {
                if ((right & 1) != 0)
                {
                    result ^= left;
                }

                var hi = left & 0x80;
                left = (byte)(left << 1);
                if (hi != 0)
                {
                    left ^= 0x1B;
                }

                right >>= 1;
            }
        }

        return result;
    }

    private static byte InvertAesFieldByte(byte value)
    {
        if (value == 0)
        {
            return 0;
        }

        byte inv = 1;
        var pow = value;
        for (var exp = 254; exp > 0; exp >>= 1)
        {
            if ((exp & 1) != 0)
            {
                inv = AesMultiply(inv, pow);
            }

            pow = AesMultiply(pow, pow);
        }

        return inv;
    }

    private static byte AesSubstitute(byte value)
    {
        var inv = InvertAesFieldByte(value);
        var result = (byte)(inv ^ 0x63);
        for (var rot = 1; rot < 5; rot++)
        {
            result ^= (byte)(((inv << rot) | (inv >> (8 - rot))) & 0xFF);
        }

        return result;
    }

    /// <summary>Expands a 16-byte AES-128 key into 11 round keys.</summary>
    internal static byte[][] ExpandAes128Key(byte[] key)
    {
        if (key is null || key.Length != 16)
        {
            throw new ArgumentException($"auth: AES-128 key must be 16 bytes, got {key?.Length ?? 0}", nameof(key));
        }

        var schedule = new byte[11][];
        for (var i = 0; i < 11; i++)
        {
            schedule[i] = new byte[16];
        }

        key.AsSpan().CopyTo(schedule[0]);
        byte rcon = 1;
        for (var r = 1; r < 11; r++)
        {
            var prev = schedule[r - 1];
            var trans = new[]
            {
                (byte)(AesSBox[prev[13]] ^ rcon),
                AesSBox[prev[14]],
                AesSBox[prev[15]],
                AesSBox[prev[12]],
            };
            for (var i = 0; i < 16; i++)
            {
                schedule[r][i] = i < 4
                    ? (byte)(prev[i] ^ trans[i])
                    : (byte)(prev[i] ^ schedule[r][i - 4]);
            }

            rcon = AesMultiply(rcon, 2);
        }

        return schedule;
    }

    /// <summary>Recovers the original AES-128 key from its round-10 key.</summary>
    internal static byte[] RecoverAes128Key(byte[] round10)
    {
        if (round10 is null || round10.Length != 16)
        {
            throw new ArgumentException($"auth: round key must be 16 bytes, got {round10?.Length ?? 0}", nameof(round10));
        }

        var cur = (byte[])round10.Clone();
        for (var r = AesRcon.Length; r > 0; r--)
        {
            var prev = new byte[16];
            for (var i = 4; i < 16; i++)
            {
                prev[i] = (byte)(cur[i] ^ cur[i - 4]);
            }

            var trans = new[]
            {
                (byte)(AesSBox[prev[13]] ^ AesRcon[r - 1]),
                AesSBox[prev[14]],
                AesSBox[prev[15]],
                AesSBox[prev[12]],
            };
            for (var i = 0; i < 4; i++)
            {
                prev[i] = (byte)(cur[i] ^ trans[i]);
            }

            cur = prev;
        }

        return cur;
    }

    internal static byte[] AesBlockEncrypt(byte[] key, byte[] block)
        => AppleFairPlayCrypto.AesSingleBlockEncrypt(key, block);

    internal static byte[] AesBlockDecrypt(byte[] key, byte[] block)
        => AppleFairPlayCrypto.AesSingleBlockDecrypt(key, block);

    internal static byte ApplyLinear(ReadOnlySpan<byte> basis, byte value)
    {
        byte result = 0;
        for (var bit = 0; bit < 8; bit++)
        {
            if (((value >> bit) & 1) != 0)
            {
                result ^= basis[bit];
            }
        }

        return result;
    }

    internal static uint[] XorshiftDecode32(uint[] values, uint seed)
    {
        var state = seed;
        var output = new uint[values.Length];
        unchecked
        {
            for (var i = 0; i < values.Length; i++)
            {
                state ^= state << 13;
                state ^= state >> 17;
                state ^= state << 5;
                output[i] = values[i] ^ state;
            }
        }

        return output;
    }

    internal static byte[] XorshiftDecode8(byte[] values, uint seed)
    {
        var state = seed;
        var output = new byte[values.Length];
        unchecked
        {
            for (var i = 0; i < values.Length; i++)
            {
                state ^= state << 13;
                state ^= state >> 17;
                state ^= state << 5;
                output[i] = (byte)(values[i] ^ (byte)state);
            }
        }

        return output;
    }

    internal static uint RotR32(uint value, uint count)
        => count == 0 ? value : (value >> (int)count) | (value << (int)(32 - count));
}
