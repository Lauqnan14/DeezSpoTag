// Ported from amcore-hiro-go v1.2.0 fairplay/session_key.go.
// SyngUp/amcore-hiro-go commit b7345e4325ddd281b621d4f9f2cde5058dc361b0.
// Modified 2026-12-12: translated from Go to C# (randomness via .NET
// RandomNumberGenerator). Upstream is licensed under the GNU AGPL v3; see
// LICENSE.amcore-hiro-go.txt in this directory.

using System.Security.Cryptography;
using System.Text;

namespace DeezSpoTag.Services.Download.Apple.FairPlay;

/// <summary>Optional deterministic overrides for SessionKeyR1 construction.</summary>
public sealed class AppleFairPlaySessionKeyParams
{
    public byte[]? Sk { get; init; }
    public byte[]? Hu { get; init; }
    public byte[]? R1 { get; init; }
    public byte[]? Iv { get; init; }
    public byte[]? Integrity { get; init; }
}

/// <summary>Decrypted SessionKeyR1 fields.</summary>
public sealed record AppleFairPlaySessionKeyDecoded(
    bool Valid,
    byte[] DASk,
    byte[] Sk,
    byte[] Hu,
    byte[] R1,
    byte[] Integrity);

public static class AppleFairPlaySessionKey
{
    /// <summary>Computes the 16-byte DASk = D(R2) from the 21-byte R2 value.</summary>
    public static byte[] DFunc(byte[] r2)
    {
        if (r2 is null || r2.Length != 21)
        {
            throw new ArgumentException($"kotone: R2 must be 21 bytes, got {r2?.Length ?? 0}", nameof(r2));
        }

        Span<byte> buf48 = stackalloc byte[48];
        r2.AsSpan().CopyTo(buf48);
        AppleFairPlayDFuncTables.Tail27.AsSpan().CopyTo(buf48[21..]);

        // Stage 1: H16 = SHA-1(R2 || TAIL27)[:16]
        var h16 = SHA1.HashData(buf48)[..16];

        // Stage 3: 47-round 16-lane S-box state machine + final-byte XOR
        var st = (byte[])AppleFairPlayDFuncTables.Stage3Init.Clone();
        for (var i = 0; i < 47; i++)
        {
            var c = buf48[i];
            for (var j = 0; j < st.Length; j++)
            {
                st[j] = AppleFairPlayDFuncTables.Stage3Sbox[st[j] ^ c];
            }
        }

        var last = buf48[47];
        for (var j = 0; j < st.Length; j++)
        {
            st[j] ^= last;
        }

        // Stage 5: single-block AES-128(K3, H16) ^ S3
        var y = AppleFairPlayCrypto.AesSingleBlockEncrypt(AppleFairPlayDFuncTables.K3, h16);
        var dask = new byte[16];
        for (var i = 0; i < 16; i++)
        {
            dask[i] = (byte)(y[i] ^ st[i]);
        }

        return dask;
    }

    /// <summary>Derives the 20-byte HU = SHA-1(config or default).</summary>
    public static byte[] DeriveHuFromConfig(string? configHex)
    {
        if (!string.IsNullOrEmpty(configHex))
        {
            var cleaned = configHex.Trim().ToLowerInvariant();
            if (cleaned.StartsWith("0x", StringComparison.Ordinal))
            {
                cleaned = cleaned[2..];
            }

            return SHA1.HashData(Encoding.ASCII.GetBytes(cleaned.ToUpperInvariant()));
        }

        return SHA1.HashData(Encoding.ASCII.GetBytes("0123456789ABCDEF"));
    }

    /// <summary>
    /// Builds the 112-byte SessionKeyR1 and 16-byte SessionKeyR1Integrity.
    /// </summary>
    public static (byte[] SessionKeyR1, byte[] Integrity) BuildSessionKeyR1(
        byte[] r2, AppleFairPlaySessionKeyParams? parameters = null)
    {
        if (r2 is null || r2.Length != 21)
        {
            throw new ArgumentException($"kotone: R2 must be 21 bytes, got {r2?.Length ?? 0}", nameof(r2));
        }

        parameters ??= new AppleFairPlaySessionKeyParams();
        var sk = parameters.Sk ?? AppleFairPlayCrypto.FillRandom(16);
        var hu = parameters.Hu ?? AppleFairPlayCrypto.FillRandom(20);
        var r1 = parameters.R1 ?? AppleFairPlayCrypto.FillRandom(44);
        var iv = parameters.Iv ?? AppleFairPlayCrypto.FillRandom(16);
        var integ = parameters.Integrity ?? AppleFairPlayCrypto.FillRandom(16);
        if (sk.Length != 16 || hu.Length != 20 || r1.Length != 44 || iv.Length != 16 || integ.Length != 16)
        {
            throw new ArgumentException("kotone: invalid SessionKeyR1 component lengths");
        }

        var dask = DFunc(r2);
        var pt96 = new byte[96];
        sk.AsSpan().CopyTo(pt96);
        hu.AsSpan().CopyTo(pt96.AsSpan(16));
        r1.AsSpan().CopyTo(pt96.AsSpan(36));
        integ.AsSpan().CopyTo(pt96.AsSpan(80));

        var ct96 = AppleFairPlayCrypto.AesCbcEncrypt(dask, iv, pt96);
        var output = new byte[112];
        iv.AsSpan().CopyTo(output);
        ct96.AsSpan().CopyTo(output.AsSpan(16));
        return (output, (byte[])integ.Clone());
    }

    /// <summary>
    /// Decrypts SessionKeyR1 with D(R2) and verifies trailing 16 bytes equal the integrity value.
    /// </summary>
    public static AppleFairPlaySessionKeyDecoded VerifySessionKeyR1(byte[] r2, byte[] sessionKeyR1, byte[] integrity)
    {
        if (sessionKeyR1 is null || sessionKeyR1.Length != 112)
        {
            throw new ArgumentException(
                $"kotone: SessionKeyR1 must be 112 bytes, got {sessionKeyR1?.Length ?? 0}", nameof(sessionKeyR1));
        }

        if (integrity is null || integrity.Length != 16)
        {
            throw new ArgumentException(
                $"kotone: SessionKeyR1Integrity must be 16 bytes, got {integrity?.Length ?? 0}", nameof(integrity));
        }

        var dask = DFunc(r2);
        var pt96 = AppleFairPlayCrypto.AesCbcDecrypt(dask, sessionKeyR1[..16], sessionKeyR1[16..112]);
        var valid = pt96.AsSpan(80, 16).SequenceEqual(integrity);
        return new AppleFairPlaySessionKeyDecoded(
            valid,
            dask,
            pt96[0..16],
            pt96[16..36],
            pt96[36..80],
            pt96[80..96]);
    }
}
