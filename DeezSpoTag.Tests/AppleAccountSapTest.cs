using System;
using System.Linq;
using System.Security.Cryptography;
using DeezSpoTag.Services.Download.Apple.Account;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Vectors ported from amcore-hiro-go v1.2.0 account/auth_test.go
/// (TestSAPCryptoParity, TestProvisioningHardwareDigestParity).
/// </summary>
public sealed class AppleAccountSapTest
{
    [Fact]
    public void Sap_crypto_matches_upstream_vectors()
    {
        var sessionKey = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        var nonce = Enumerable.Range(17, 16).Select(i => (byte)i).ToArray();
        var blob = Enumerable.Range(0, 448).Select(i => (byte)(i * 7)).ToArray();
        var signature = AppleAccountSap.SignSapRequest(
            sessionKey, nonce, blob, "<plist>hello</plist>"u8.ToArray());
        Assert.Equal(
            "9d6006a26b66d9ee19eede664414c66f8c1d0448bd9f1846ad6336cabd9a41a9",
            Convert.ToHexString(SHA256.HashData(signature)).ToLowerInvariant());

        var message = Enumerable.Range(0, 36).Select(i => (byte)i).ToArray();
        var seed = Enumerable.Range(0, 20).Select(i => (byte)i).ToArray();
        var oaep = AppleAccountSap.EncodeInitialOaep(message, seed);
        Assert.Equal(
            "4400cab9404347548e920cf6ecaf094e525f4fc9e0be8ff60d4d73e9dcbf1f45",
            Convert.ToHexString(SHA256.HashData(oaep)).ToLowerInvariant());

        var b = Enumerable.Range(0, 64).Select(i => (byte)i).ToArray();
        var encrypted = AppleAccountSap.EncryptInitialPayload(b[0..16], b[16..32], b[0..11], b[32..48], b[48..64], 66);
        Assert.Equal(
            "6968e23d9728cbbe0b54e1f5e1e77911d9a902ee38abb94e95b5754650020b1db53f46ce8889b6b7efdf3cab02bb4522",
            Convert.ToHexString(encrypted).ToLowerInvariant());
    }

    [Fact]
    public void Provisioning_hardware_digest_matches_upstream_vector()
    {
        var hwHash = Enumerable.Range(0, 20).Select(i => (byte)i).ToArray();
        var startParams = AppleAccountProvisioning.GetStartHardwareParams();
        var digest = AppleAccountProvisioning.MakeProvisioningHardwareDigest(hwHash, startParams[..256]);
        Assert.Equal(
            "449ecba50794c26b710a5a59f30e417159a2349e",
            Convert.ToHexString(digest).ToLowerInvariant());
    }
}
