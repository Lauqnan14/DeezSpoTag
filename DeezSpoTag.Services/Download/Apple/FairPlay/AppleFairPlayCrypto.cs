// Ported from amcore-hiro-go v1.2.0 fairplay/session_key.go (AES helpers).
// SyngUp/amcore-hiro-go commit b7345e4325ddd281b621d4f9f2cde5058dc361b0.
// Modified 2026-12-12: translated from Go to C#. Upstream is licensed under
// the GNU AGPL v3; see LICENSE.amcore-hiro-go.txt in this directory.

using System.Security.Cryptography;

namespace DeezSpoTag.Services.Download.Apple.FairPlay;

/// <summary>No-padding AES-128 block helpers plus CSPRNG fills, mirroring upstream.</summary>
internal static class AppleFairPlayCrypto
{
    internal static byte[] FillRandom(int count) => RandomNumberGenerator.GetBytes(count);

    /// <summary>
    /// Encrypts exactly one 16-byte block with AES-128. The FairPlay wire
    /// protocol (and the upstream Go implementation, which applies a raw
    /// AES block operation) specifies this single-block operation at every
    /// call site: D(R2), the CKC wrap key, the encrypted content key,
    /// sbsync key derivation, and the Apple-account block-chaining loops,
    /// which all feed the cipher one block at a time. CBC with a zero IV
    /// is byte-identical to ECB for a single block, so the protocol bytes
    /// are unchanged, while multi-block ECB encryption (which leaks
    /// plaintext patterns between blocks) cannot be expressed through
    /// this API: anything other than one block is rejected. Do not widen
    /// this to multiple blocks; chain blocks explicitly at the call site
    /// instead, as the account loops do.
    /// </summary>
    internal static byte[] AesSingleBlockEncrypt(byte[] key, byte[] block)
    {
        ValidateSingleBlock(block);
        return Crypt(key, new byte[16], block, CipherMode.CBC, encrypt: true);
    }

    /// <summary>Decrypts exactly one 16-byte block; see <see cref="AesSingleBlockEncrypt"/>.</summary>
    internal static byte[] AesSingleBlockDecrypt(byte[] key, byte[] block)
    {
        ValidateSingleBlock(block);
        return Crypt(key, new byte[16], block, CipherMode.CBC, encrypt: false);
    }

    private static void ValidateSingleBlock(byte[] block)
    {
        if (block is null || block.Length != 16)
        {
            throw new ArgumentException(
                $"kotone: single-block AES input must be exactly 16 bytes, got {block?.Length ?? 0}", nameof(block));
        }
    }

    internal static byte[] AesCbcEncrypt(byte[] key, byte[] iv, byte[] data)
    {
        ValidateCbc(iv, data, "plaintext");
        return Crypt(key, iv, data, CipherMode.CBC, encrypt: true);
    }

    internal static byte[] AesCbcDecrypt(byte[] key, byte[] iv, byte[] data)
    {
        ValidateCbc(iv, data, "ciphertext");
        return Crypt(key, iv, data, CipherMode.CBC, encrypt: false);
    }

    private static void ValidateCbc(byte[] iv, byte[] data, string kind)
    {
        if (iv is null || iv.Length != 16)
        {
            throw new ArgumentException($"kotone: CBC IV must be 16 bytes, got {iv?.Length ?? 0}", nameof(iv));
        }

        if (data.Length == 0 || data.Length % 16 != 0)
        {
            throw new ArgumentException(
                $"kotone: CBC {kind} length {data.Length} must be positive multiple of 16", nameof(data));
        }
    }

    private static byte[] Crypt(byte[] key, byte[]? iv, byte[] data, CipherMode mode, bool encrypt)
    {
        if (data.Length % 16 != 0)
        {
            throw new ArgumentException(
                $"kotone: AES data length {data.Length} not multiple of 16", nameof(data));
        }

        using var aes = Aes.Create();
        aes.Key = key;
        if (iv is not null)
        {
            aes.IV = iv;
        }

        aes.Mode = mode;
        aes.Padding = PaddingMode.None;
        using var transform = encrypt ? aes.CreateEncryptor() : aes.CreateDecryptor();
        return transform.TransformFinalBlock(data, 0, data.Length);
    }
}
