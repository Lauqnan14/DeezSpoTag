using System;
using System.Buffers.Binary;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using DeezSpoTag.Services.Download.Apple.FairPlay;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Vectors ported from amcore-hiro-go v1.2.0 fairplay/kotone_test.go
/// (TestMovieIDParity, TestDFuncParity, TestCKCParity, TestSPCEndToEndWithCKC)
/// and fairplay/ckc_test.go (buildCKCForTest format).
/// </summary>
public sealed class AppleFairPlaySpcTest
{
    [Theory]
    [InlineData(0u, 0x076f88c6cb384debUL)]
    [InlineData(1u, 0x70bcdd092d86b362UL)]
    [InlineData(7u, 0x5cbde29b54cfb7e8UL)]
    [InlineData(42u, 0x68773a9e18a69b21UL)]
    [InlineData(305419896u, 0x9e4f05e381d0d404UL)]
    public void Movie_id_matches_upstream_vectors(uint seed, ulong expected)
    {
        var got = AppleFairPlayMovieId.GenerateSeeded(seed);
        Assert.Equal(expected, got);
        Assert.True(AppleFairPlayMovieId.IsValid(got));
    }

    [Theory]
    [InlineData("000d1a2734414e5b6875828f9ca9b6c3d0ddeaf704", "386fc032f786ca10c0a0f99215ad92e5")]
    [InlineData("25323f4c596673808d9aa7b4c1cedbe8f5020f1c29", "9923b852c37791b65603d1ec5e86480f")]
    [InlineData("4a5764717e8b98a5b2bfccd9e6f3000d1a2734414e", "acc57fe3971a3a119907773cd4293de7")]
    public void D_func_matches_upstream_vectors(string r2Hex, string expectedHex)
    {
        var got = AppleFairPlaySessionKey.DFunc(Convert.FromHexString(r2Hex));
        Assert.Equal(expectedHex, Convert.ToHexString(got).ToLowerInvariant());
    }

    [Fact]
    public void Ckc_parity_blob_and_unwrap()
    {
        var r1 = Enumerable.Range(0, 44).Select(i => (byte)i).ToArray();
        var antiReplay = Enumerable.Range(16, 16).Select(i => (byte)i).ToArray();
        var sk = Enumerable.Range(32, 16).Select(i => (byte)i).ToArray();
        var contentKey = Enumerable.Range(48, 16).Select(i => (byte)i).ToArray();
        var contentIv = Enumerable.Range(64, 16).Select(i => (byte)i).ToArray();
        var ivSeed = Encoding.ASCII.GetBytes("0123456789abcdef");

        var wrapKey = AppleFairPlayCkc.CkcWrapKey(r1, antiReplay);
        Assert.Equal("d0d67b09f340d52579b79da5c2ac031b", Convert.ToHexString(wrapKey).ToLowerInvariant());

        var blob = BuildCkcForTest(r1, antiReplay, sk, contentKey, contentIv, ivSeed);
        const string wantBlob = "00000001000000003031323334353637383961626364656600000080edba85abac85ee8bb191d9a0e9eb0538f218430324e19fcae041884ba806e9b15e568cbda0e4e754fc1ca87236751b774dcb793766f7a7159cb7b9bc01d16e71109ea784e296a6074e32cf869c88504f5f1511ee6b5fad73eb65456d6b3b22a8ed2713871cd2a623b34dd1f916c5d2fe94bb680574a399f300bacb32f18ea664";
        Assert.Equal(wantBlob, Convert.ToHexString(blob).ToLowerInvariant());

        var unwrapped = AppleFairPlayCkc.UnwrapCkc(
            AppleFairPlayCkc.ParseCkc(blob), r1, antiReplay, sk);
        Assert.Equal(contentKey, unwrapped.Key);
        Assert.Equal(contentIv, unwrapped.Iv);
    }

    [Fact]
    public void Spc_end_to_end_with_simulated_server_ckc()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=test-fps-leaf", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1));
        var certDer = cert.Export(X509ContentType.Cert);

        const string keyUri = "skd://itunes.apple.com/P000000000/s1/e1";
        var artifact = AppleFairPlaySpc.BuildSpc(new AppleFairPlaySpcRequest
        {
            CertDer = certDer,
            KeyUri = keyUri,
            AdamId = 1479599888,
            Now = 1700000000,
        });

        Assert.Equal(keyUri, artifact.Materials.AssetId);
        Assert.Equal(16, artifact.Materials.Spck.Length);
        Assert.Equal(44, artifact.Materials.R1.Length);
        Assert.Equal(21, artifact.Materials.R2.Length);

        var wantKey = Encoding.ASCII.GetBytes("0123456789abcdef");
        var wantIv = Encoding.ASCII.GetBytes("fedcba9876543210");
        var ckcBytes = BuildCkcForTest(
            artifact.Materials.R1,
            artifact.Materials.AntiReplaySeed,
            artifact.Materials.Sk,
            wantKey,
            wantIv,
            Encoding.ASCII.GetBytes("1122334455667788"));
        var unwrapped = AppleFairPlayCkc.UnwrapCkc(
            AppleFairPlayCkc.ParseCkc(ckcBytes),
            artifact.Materials.R1,
            artifact.Materials.AntiReplaySeed,
            artifact.Materials.Sk);
        Assert.Equal(wantKey, unwrapped.Key);
        Assert.Equal(wantIv, unwrapped.Iv);
    }

    // The FairPlay helpers expose exactly one AES block: byte-identical to
    // the protocol's raw block operation (FIPS-197 vector) and multi-block
    // input is rejected instead of silently becoming ECB encryption.
    [Fact]
    public void SingleBlockAes_MatchesFips197VectorAndRejectsMultiBlockInput()
    {
        var cryptoType = typeof(AppleFairPlayCkc).Assembly.GetType(
            "DeezSpoTag.Services.Download.Apple.FairPlay.AppleFairPlayCrypto")!;
        var encrypt = cryptoType.GetMethod("AesSingleBlockEncrypt", BindingFlags.NonPublic | BindingFlags.Static)!;
        var decrypt = cryptoType.GetMethod("AesSingleBlockDecrypt", BindingFlags.NonPublic | BindingFlags.Static)!;
        var key = Convert.FromHexString("000102030405060708090a0b0c0d0e0f");
        var plain = Convert.FromHexString("00112233445566778899aabbccddeeff");

        var cipher = (byte[])encrypt.Invoke(null, new object[] { key, plain })!;
        Assert.Equal("69c4e0d86a7b0430d8cdb78070b4c55a", Convert.ToHexString(cipher).ToLowerInvariant());
        Assert.Equal(plain, (byte[])decrypt.Invoke(null, new object[] { key, cipher })!);

        foreach (var method in new[] { encrypt, decrypt })
        {
            var multiBlock = Assert.Throws<TargetInvocationException>(
                () => method.Invoke(null, new object[] { key, new byte[32] }));
            Assert.IsType<ArgumentException>(multiBlock.InnerException);
            var shortBlock = Assert.Throws<TargetInvocationException>(
                () => method.Invoke(null, new object[] { key, new byte[15] }));
            Assert.IsType<ArgumentException>(shortBlock.InnerException);
        }
    }

    // Mirrors upstream fairplay/ckc_test.go buildCKCForTest using .NET AES.
    private static byte[] BuildCkcForTest(
        byte[] r1, byte[] antiReplaySeed, byte[] sk, byte[] contentKey, byte[] contentIv, byte[] ivSeed)
    {
        // Upstream encrypts the single 16-byte content-key block with a raw
        // AES block operation; CBC with a zero IV is byte-identical for one
        // block (mirrors the production single-block helper's restriction).
        var encParcel = AesCrypt(sk, new byte[16], contentKey, CipherMode.CBC, encrypt: true);
        var encCk = contentIv.Concat(encParcel).ToArray();
        var payload = CkcSlabBytes(AppleFairPlayCkc.TagR1Value, r1)
            .Concat(CkcSlabBytes(AppleFairPlayCkc.TagEncryptedCk, encCk))
            .ToArray();
        var wrapKey = AppleFairPlayCkc.CkcWrapKey(r1, antiReplaySeed);
        var ciphertext = AesCrypt(wrapKey, ivSeed, payload, CipherMode.CBC, encrypt: true);

        var output = new byte[28 + ciphertext.Length];
        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(4, 4), 0);
        ivSeed.AsSpan().CopyTo(output.AsSpan(8, 16));
        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(24, 4), (uint)ciphertext.Length);
        ciphertext.AsSpan().CopyTo(output.AsSpan(28));
        return output;
    }

    private static byte[] CkcSlabBytes(ulong tag, byte[] value)
    {
        var total = ((value.Length / 16) + 1) * 16;
        var output = new byte[16 + total];
        BinaryPrimitives.WriteUInt64BigEndian(output.AsSpan(0, 8), tag);
        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(8, 4), (uint)total);
        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(12, 4), (uint)value.Length);
        value.AsSpan().CopyTo(output.AsSpan(16, value.Length));
        return output;
    }

    private static byte[] AesCrypt(byte[] key, byte[]? iv, byte[] data, CipherMode mode, bool encrypt)
    {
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
