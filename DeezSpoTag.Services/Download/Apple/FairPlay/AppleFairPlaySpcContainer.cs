// Ported from amcore-hiro-go v1.2.0 fairplay/container.go.
// SyngUp/amcore-hiro-go commit b7345e4325ddd281b621d4f9f2cde5058dc361b0.
// Modified 2026-12-12: translated from Go to C# (X.509/RSA-OAEP via .NET
// cryptography). Upstream is licensed under the GNU AGPL v3; see
// LICENSE.amcore-hiro-go.txt in this directory.

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace DeezSpoTag.Services.Download.Apple.FairPlay;

/// <summary>Selected RSA-2048 leaf certificate from an FPS bundle.</summary>
internal sealed record AppleFairPlayLeafCert(
    int Index,
    int Offset,
    byte[] Der,
    byte[] Sha1,
    X509Certificate2 Certificate);

internal sealed record AppleFairPlayParsedSpcContainer(
    uint Version,
    uint Reserved,
    byte[] DataIv,
    byte[] WrappedKey,
    byte[] CertHash,
    uint PayloadLength,
    byte[] Payload,
    byte[]? UnwrappedSpck,
    byte[]? PlaintextTllv);

internal static class AppleFairPlaySpcContainer
{
    internal const uint SpcVersion = 2;
    internal const uint SpcReserved = 0;
    internal const int HeaderLength = 304;
    internal const int DataIvLength = 16;
    internal const int SpckLength = 16;
    private const int WrappedKeyLength = 256;
    private const int CertHashLength = 20;

    /// <summary>Splits one or more concatenated X.509 DER certificates.</summary>
    internal static (List<byte[]> Certs, List<int> Offsets) SplitDerCerts(ReadOnlySpan<byte> bundle)
    {
        if (bundle.IsEmpty)
        {
            throw new ArgumentException("kotone: empty certificate buffer", nameof(bundle));
        }

        var certs = new List<byte[]>();
        var offsets = new List<int>();
        var off = 0;
        while (off < bundle.Length)
        {
            if (off + 2 > bundle.Length || bundle[off] != 0x30)
            {
                throw new ArgumentException($"kotone: expected ASN.1 SEQUENCE (0x30) at offset {off}");
            }

            var lenByte = bundle[off + 1];
            int elemLen;
            if ((lenByte & 0x80) != 0)
            {
                var numOctets = lenByte & 0x7F;
                if (numOctets == 0 || numOctets > 4 || off + 2 + numOctets > bundle.Length)
                {
                    throw new ArgumentException($"kotone: invalid DER length at offset {off}");
                }

                var bodyLen = 0;
                for (var i = 0; i < numOctets; i++)
                {
                    bodyLen = (bodyLen << 8) | bundle[off + 2 + i];
                }

                elemLen = 2 + numOctets + bodyLen;
            }
            else
            {
                elemLen = 2 + lenByte;
            }

            if (elemLen <= 2 || off + elemLen > bundle.Length)
            {
                throw new ArgumentException($"kotone: DER certificate at offset {off} extends beyond buffer");
            }

            certs.Add(bundle[off..(off + elemLen)].ToArray());
            offsets.Add(off);
            off += elemLen;
        }

        return (certs, offsets);
    }

    /// <summary>Selects the RSA-2048 leaf certificate from a single DER or concatenated bundle.</summary>
    internal static AppleFairPlayLeafCert SelectLeafCert(ReadOnlySpan<byte> bundle)
    {
        var (raws, offsets) = SplitDerCerts(bundle);
        AppleFairPlayLeafCert? chosen = null;
        for (var i = 0; i < raws.Count; i++)
        {
            X509Certificate2 cert;
            try
            {
                cert = new X509Certificate2(raws[i]);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new ArgumentException($"kotone: parse X.509 cert[{i}]: {ex.Message}", nameof(bundle), ex);
            }

            using var rsa = cert.GetRSAPublicKey();
            if (rsa is null || rsa.KeySize != 2048)
            {
                cert.Dispose();
                continue;
            }

            chosen?.Certificate.Dispose();
            chosen = new AppleFairPlayLeafCert(
                i,
                offsets[i],
                raws[i],
                SHA1.HashData(raws[i]),
                cert);
        }

        return chosen ?? throw new ArgumentException("kotone: no RSA-2048 leaf certificate found in bundle");
    }

    /// <summary>Wraps a 16-byte-aligned plaintext TLLV stream into an SPC v2 message.</summary>
    internal static byte[] BuildContainer(byte[] tllvBytes, byte[] certDer, byte[]? spck, byte[]? dataIv)
    {
        if (tllvBytes.Length == 0 || tllvBytes.Length % 16 != 0)
        {
            throw new ArgumentException(
                $"kotone: tllv length {tllvBytes.Length} must be positive multiple of 16", nameof(tllvBytes));
        }

        spck ??= AppleFairPlayCrypto.FillRandom(SpckLength);
        dataIv ??= AppleFairPlayCrypto.FillRandom(DataIvLength);
        if (spck.Length != SpckLength || dataIv.Length != DataIvLength)
        {
            throw new ArgumentException("kotone: spck and dataIV must be 16 bytes each");
        }

        var leaf = SelectLeafCert(certDer);
        using (leaf.Certificate)
        {
            byte[] wrappedKey;
            using (var rsa = leaf.Certificate.GetRSAPublicKey()!)
            {
                wrappedKey = rsa.Encrypt(spck, RSAEncryptionPadding.OaepSHA256);
            }

            if (wrappedKey.Length != WrappedKeyLength)
            {
                throw new InvalidOperationException($"kotone: unexpected wrappedKey length {wrappedKey.Length}");
            }

            var payload = AppleFairPlayCrypto.AesCbcEncrypt(spck, dataIv, tllvBytes);
            var output = new byte[HeaderLength + payload.Length];
            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(0x00, 4), SpcVersion);
            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(0x04, 4), SpcReserved);
            dataIv.AsSpan().CopyTo(output.AsSpan(0x08, DataIvLength));
            wrappedKey.AsSpan().CopyTo(output.AsSpan(0x18, WrappedKeyLength));
            leaf.Sha1.AsSpan().CopyTo(output.AsSpan(0x118, CertHashLength));
            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(0x12C, 4), (uint)payload.Length);
            payload.AsSpan().CopyTo(output.AsSpan(0x130));
            return output;
        }
    }

    /// <summary>Parses and validates an SPC v2 container (no private-key unwrap; caller supplies SPCK).</summary>
    internal static AppleFairPlayParsedSpcContainer ParseContainer(
        byte[] data, ReadOnlySpan<byte> expectedCertDer, byte[]? spck)
    {
        if (data.Length < HeaderLength)
        {
            throw new ArgumentException($"kotone: SPC buffer too short ({data.Length} < {HeaderLength})", nameof(data));
        }

        var version = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(0x00, 4));
        var reserved = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(0x04, 4));
        var dataIv = data[0x08..0x18];
        var wrappedKey = data[0x18..0x118];
        var certHash = data[0x118..0x12C];
        var payloadLength = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(0x12C, 4));
        var payload = data[0x130..];

        if (version != SpcVersion)
        {
            throw new ArgumentException($"kotone: unsupported SPC version {version}");
        }

        if (reserved != SpcReserved)
        {
            throw new ArgumentException($"kotone: non-zero SPC reserved field {reserved}");
        }

        if (payloadLength == 0 || payloadLength % 16 != 0)
        {
            throw new ArgumentException($"kotone: invalid SPC payload length {payloadLength}");
        }

        if ((int)payloadLength != payload.Length)
        {
            throw new ArgumentException(
                $"kotone: SPC payload length mismatch ({payloadLength} != {payload.Length})");
        }

        if (!expectedCertDer.IsEmpty)
        {
            var leaf = SelectLeafCert(expectedCertDer);
            using (leaf.Certificate)
            {
                if (!certHash.AsSpan().SequenceEqual(leaf.Sha1))
                {
                    throw new ArgumentException("kotone: SPC certHash does not match leaf certificate");
                }
            }
        }

        byte[]? plain = null;
        if (spck is { Length: > 0 })
        {
            plain = AppleFairPlayCrypto.AesCbcDecrypt(spck, dataIv, payload);
        }

        return new AppleFairPlayParsedSpcContainer(
            version, reserved, dataIv, wrappedKey, certHash, payloadLength, payload, null, plain);
    }
}
