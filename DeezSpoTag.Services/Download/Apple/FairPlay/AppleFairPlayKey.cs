// Ported from amcore-hiro-go v1.2.0 fairplay/key.go. SyngUp/amcore-hiro-go
// commit b7345e4325ddd281b621d4f9f2cde5058dc361b0. Modified 2026-12-12:
// translated from Go to C#; AES-128-CBC uses .NET cryptography instead of
// upstream's hand-written assembly kernels (same no-padding CBC semantics).
// Upstream is licensed under the GNU AGPL v3; see
// LICENSE.amcore-hiro-go.txt in this directory.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DeezSpoTag.Services.Download.Apple.FairPlay;

/// <summary>
/// Immutable FairPlay AES-128-CBC content key (key + IV). Safe for concurrent
/// use; each sample decryption starts from the key's IV. Mirrors the decrypt
/// behavior of DecryptionStreamProcessor: the 16-byte-aligned prefix is
/// decrypted in place and any shorter tail is left unchanged.
/// </summary>
public sealed class AppleFairPlayKey
{
    public const int KeySize = 16;
    public const int IvSize = 16;
    public const int BinaryKeySize = KeySize + IvSize;

    private readonly byte[] _key;
    private readonly byte[] _iv;

    public AppleFairPlayKey(ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv)
    {
        if (key.Length != KeySize)
        {
            throw new ArgumentException($"fairplay: invalid key length {key.Length} (want {KeySize})", nameof(key));
        }

        if (iv.Length != IvSize)
        {
            throw new ArgumentException($"fairplay: invalid IV length {iv.Length} (want {IvSize})", nameof(iv));
        }

        _key = key.ToArray();
        _iv = iv.ToArray();
    }

    /// <summary>Returns a copy of the 16-byte AES-128 content key.</summary>
    public byte[] KeyBytes => (byte[])_key.Clone();

    /// <summary>Returns a copy of the 16-byte CBC initialization vector.</summary>
    public byte[] IvBytes => (byte[])_iv.Clone();

    /// <summary>
    /// Decrypts the sample in place: the 16-byte-aligned prefix runs through
    /// AES-128-CBC, leaving any shorter tail unchanged.
    /// </summary>
    public void DecryptSample(Span<byte> sample)
    {
        var aligned = sample.Length & ~15;
        if (aligned == 0)
        {
            return;
        }

        using var aes = Aes.Create();
        aes.Key = _key;
        aes.IV = _iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;
        using var decryptor = aes.CreateDecryptor();
        var plain = decryptor.TransformFinalBlock(sample[..aligned].ToArray(), 0, aligned);
        plain.CopyTo(sample);
    }

    /// <summary>Encodes the key as 32 raw bytes (key || iv).</summary>
    public byte[] MarshalBinary()
    {
        var output = new byte[BinaryKeySize];
        _key.CopyTo(output, 0);
        _iv.CopyTo(output, KeySize);
        return output;
    }

    /// <summary>
    /// Decodes a key from either its 32-byte binary representation
    /// (key || iv) or a compact JSON object {"key":"&lt;b64&gt;","iv":"&lt;b64&gt;"}.
    /// </summary>
    public static AppleFairPlayKey UnmarshalKey(ReadOnlySpan<byte> raw)
    {
        if (raw.Length == BinaryKeySize && raw[0] != (byte)'{')
        {
            return new AppleFairPlayKey(raw[..KeySize], raw[KeySize..]);
        }

        using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(raw));
        var root = doc.RootElement;
        var keyBytes = DecodeBase64Flexible(GetRequiredString(root, "key"));
        var ivBytes = DecodeBase64Flexible(GetRequiredString(root, "iv"));
        return new AppleFairPlayKey(keyBytes, ivBytes);
    }

    private static string GetRequiredString(JsonElement root, string property)
    {
        if (!root.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.String)
        {
            throw new InvalidOperationException($"fairplay: key JSON missing string field \"{property}\"");
        }

        return value.GetString() ?? string.Empty;
    }

    private static byte[] DecodeBase64Flexible(string value)
    {
        // Accepts standard-alphabet base64 with or without padding, matching
        // upstream's RawStdEncoding-then-StdEncoding fallback.
        var normalized = value.Trim().Replace('-', '+').Replace('_', '/');
        var remainder = normalized.Length % 4;
        if (remainder == 1)
        {
            throw new FormatException("fairplay: invalid base64 length");
        }

        if (remainder > 0)
        {
            normalized = normalized.PadRight(normalized.Length + (4 - remainder), '=');
        }

        return Convert.FromBase64String(normalized);
    }
}
