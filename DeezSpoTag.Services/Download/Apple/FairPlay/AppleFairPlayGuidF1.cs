// Ported from amcore-hiro-go v1.2.0 fairplay/guid_f1_gen.go (helper routines
// and digest assembly; the generated tables and straight-line SL1/SL2 bodies
// live in AppleFairPlayGuidF1Generated.cs). SyngUp/amcore-hiro-go commit
// b7345e4325ddd281b621d4f9f2cde5058dc361b0. Modified 2026-12-12: translated
// from Go to C#. Upstream is licensed under the GNU AGPL v3; see
// LICENSE.amcore-hiro-go.txt in this directory.

using System.Text;

namespace DeezSpoTag.Services.Download.Apple.FairPlay;

public static class AppleFairPlayGuidF1
{
    private static byte Rol8(byte x, int r) => (byte)((x << r) | (x >> (8 - r)));

    private static byte Ror8(byte x, int r) => (byte)((x >> r) | (x << (8 - r)));

    private static int CalcN(byte[] aidBytes)
    {
        var total = 0;
        for (var i = 0; i < 371; i++)
        {
            total += aidBytes[i % aidBytes.Length];
        }

        var rem = (5 - total) % 121;
        if (rem < 0)
        {
            rem += 121;
        }

        return 80 + rem;
    }

    private static byte[] Mix1312(byte[] input, byte xorMask)
    {
        var b = new byte[328];
        for (var i = 0; i < 328; i++)
        {
            b[i] = input[i % input.Length];
        }

        unchecked
        {
            for (var i = 0; i < 1312; i++)
            {
                var idx = i % 328;
                var a = Rol8(b[(idx + 315) % 328], 3);
                var c = Rol8(b[(idx + 271) % 328], 5);
                var d = Ror8(b[(idx + 173) % 328], 1);
                b[idx] = (byte)((a ^ b[idx]) + c - d);
            }

            for (var i = 0; i < b.Length; i++)
            {
                b[i] ^= xorMask;
            }
        }

        return b;
    }

    private static void AbsorbXor(byte[] output, byte[] s, byte[] k, byte[] b, byte mask)
    {
        var n = output.Length;
        foreach (var arr in new[] { s, k, b })
        {
            for (var i = 0; i < arr.Length; i++)
            {
                output[i % n] ^= (byte)(arr[i] ^ mask);
            }
        }
    }

    private static byte[] Diffuse256Stage1(byte[] mEnc)
    {
        var n = mEnc.Length;
        var m = new byte[n];
        for (var i = 0; i < n; i++)
        {
            m[i] = (byte)(mEnc[i] ^ 0x47);
        }

        for (var i = 0; i < 256; i++)
        {
            var j = i % n;
            var a = Rol8(m[(i + n - (7 % n)) % n], 1);
            var b = Rol8(m[(i + n - (37 % n)) % n], 6);
            var c = Rol8(m[(i + n - (177 % n)) % n], 5);
            m[j] ^= (byte)(a ^ b ^ c);
        }

        return m;
    }

    private static byte[] Diffuse256Stage2(byte[] output)
    {
        // Go computes (c-37) and (c-177) in uint32, so they wrap for small i;
        // reproduce the wrapping explicitly before the modulo.
        unchecked
        {
            for (var i = 0; i < 256; i++)
            {
                var j = i % 20;
                uint c = (uint)(20 + i);
                var a = Rol8(output[(int)((c - 7) % 20)], 1);
                var b = Rol8(output[(int)((c - 37) % 20)], 6);
                var d = Rol8(output[(int)((c - 177) % 20)], 5);
                output[j] ^= (byte)(a ^ b ^ d);
            }
        }

        return output;
    }

    /// <summary>
    /// Computes the full 20-byte F1 digest for a 16-hex ASCII android_id.
    /// </summary>
    public static byte[] Digest20(string androidId)
    {
        if (string.IsNullOrEmpty(androidId))
        {
            throw new ArgumentException("kotone: android_id must be a non-empty ASCII string", nameof(androidId));
        }

        var aidBytes = Encoding.ASCII.GetBytes(androidId);
        var n = CalcN(aidBytes);

        var b1 = Mix1312(aidBytes, 0x54);
        // SL1 mutates K in place; Go copies the [64]byte array by value, so
        // clone the shared tables here to keep the generated tables pristine.
        var k1 = (byte[])AppleFairPlayGuidF1Generated.F1K1Init.Clone();
        var s1 = new byte[64];
        var t1 = new ulong[1024];
        AppleFairPlayGuidF1Generated.F1C1Sl1(b1, k1, s1, t1);

        var m = new byte[n];
        Array.Fill(m, (byte)0x72);
        AppleFairPlayGuidF1Generated.F1C1Sl2(m, n, t1);
        AbsorbXor(m, s1, k1, b1, 0x54);
        var mPlain = Diffuse256Stage1(m);

        var b2 = Mix1312(mPlain, 0x47);
        var k2 = (byte[])AppleFairPlayGuidF1Generated.F1K2Init.Clone();
        var s2 = new byte[64];
        var t2 = new ulong[1024];
        AppleFairPlayGuidF1Generated.F1C2Sl1(b2, k2, s2, t2);

        var output = new byte[20];
        Array.Fill(output, (byte)0xc5);
        AppleFairPlayGuidF1Generated.F1C2Sl2(output, t2);
        AbsorbXor(output, s2, k2, b2, 0x47);
        return Diffuse256Stage2(output);
    }

    /// <summary>Returns the 18-byte F1 segment bytes for android_id.</summary>
    public static byte[] GetF1(string androidId) => Digest20(androidId)[..18];
}
