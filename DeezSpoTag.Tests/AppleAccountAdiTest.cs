using System;
using System.Linq;
using DeezSpoTag.Services.Download.Apple.Account;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Vectors ported from amcore-hiro-go v1.2.0 account/auth_test.go
/// (TestADIHashesAndOTPsParity, TestDeviceKeyDecodingParity).
/// </summary>
public sealed class AppleAccountAdiTest
{
    [Fact]
    public void Arithmetic_hash_and_store_otp_match_upstream_vectors()
    {
        var seed = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        var deviceKey = Enumerable.Range(16, 16).Select(i => (byte)i).ToArray();
        const uint counter = 56666666;

        var hash = AppleAccountStateBody.ArithmeticHash(seed);
        Assert.Equal(
            "d9a9fc1a9856ce095dc0bd918967db7ea5d2d8628a22b63d84f434db37c0ab69",
            Convert.ToHexString(hash).ToLowerInvariant());

        var otp = AppleAccountStateBody.GenerateStoreOtp(seed, counter, deviceKey);
        Assert.Equal("a5c371a19e8bacbf69fe0b7699fa8b41", Convert.ToHexString(otp).ToLowerInvariant());
    }

    [Fact]
    public void Device_key_decoding_matches_upstream_vector()
    {
        var sec272 = Enumerable.Range(0, 272).Select(i => (byte)(i * 17 + 5)).ToArray();
        var decoded = AppleAccountStateBody.DecodeStoreSecondary(sec272);
        Assert.Equal(272, decoded.Length);
        var deviceKey = AppleAccountStateBody.DecodeStoreDeviceKey(decoded);
        Assert.Equal("3cdab46dab6a5f837f851ea5ea2ef4c3", Convert.ToHexString(deviceKey).ToLowerInvariant());
    }

    [Fact]
    public void State_body_json_round_trips_and_validates()
    {
        var body = new AppleAccountStateBody
        {
            Profile = AppleAccountStateBody.ProfileStore,
            ProfileData = Enumerable.Repeat((byte)1, 60).ToArray(),
            Secondary = Enumerable.Repeat((byte)2, 272).ToArray(),
            EncryptedSeed = Enumerable.Repeat((byte)3, 32).ToArray(),
            ExtraData = Enumerable.Repeat((byte)4, 8).ToArray(),
            Option = 7,
        };
        var roundTripped = AppleAccountStateBody.FromJson(body.ToJson());
        Assert.Equal(body.Profile, roundTripped.Profile);
        Assert.Equal(body.ProfileData, roundTripped.ProfileData);
        Assert.Equal(body.Secondary, roundTripped.Secondary);
        Assert.Equal(body.EncryptedSeed, roundTripped.EncryptedSeed);
        Assert.Equal(body.ExtraData, roundTripped.ExtraData);
        Assert.Equal(7, roundTripped.Option);

        body.Secondary = new byte[10];
        Assert.Throws<ArgumentException>(() => body.Validate());
    }
}
