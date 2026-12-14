using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using DeezSpoTag.Services.Download.Apple.FairPlay;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Vectors ported from amcore-hiro-go v1.2.0 fairplay/kotone_test.go
/// (TestGUIDAndF1Parity, TestIdentityParity) and fairplay/key.go behavior.
/// </summary>
public sealed class AppleFairPlayIdentityTest
{
    [Theory]
    [InlineData("4b83c5e60a33f2d6", "2c3362d531abd4c8b7ad8024e64f1d0a63caf312", "2c3362d531abd4c8b7ad8024e64f1d0a63ca.00000000000000.00000000000000.56630dc1f5028e.00000000000000.00000000000000")]
    [InlineData("0000000000000000", "8b8b4e6a39ef24afd3bd1de82b7c0ccebfd0bc3f", "8b8b4e6a39ef24afd3bd1de82b7c0ccebfd0.00000000000000.00000000000000.e6c2e29326a662.00000000000000.00000000000000")]
    [InlineData("ffffffffffffffff", "d2acbf71a51822f7a3c82a5f91f1089d5ccd42aa", "d2acbf71a51822f7a3c82a5f91f1089d5ccd.00000000000000.00000000000000.66b06ade021c3f.00000000000000.00000000000000")]
    [InlineData("1234567890abcdef", "f7ac910086890f9e8e87bf596475f7555929ee19", "f7ac910086890f9e8e87bf596475f7555929.00000000000000.00000000000000.368e44c8916e9c.00000000000000.00000000000000")]
    [InlineData("deadbeefcafebabe", "1b3ab6cab41bc775742b2b664a973067b53062f9", "1b3ab6cab41bc775742b2b664a973067b530.00000000000000.00000000000000.27116ee176270d.00000000000000.00000000000000")]
    public void Guid_and_f1_match_upstream_vectors(string androidId, string digest20, string guid)
    {
        var digest = AppleFairPlayGuidF1.Digest20(androidId);
        Assert.Equal(digest20, Convert.ToHexString(digest).ToLowerInvariant());

        var built = AppleFairPlayGuid.BuildGuid(androidId, "", "");
        Assert.Equal(guid, built);
        Assert.True(AppleFairPlayGuid.VerifyGuid(built, androidId));
    }

    [Theory]
    [InlineData("alice@example.com", "0eb37c145f84e3a8", "76263e599f02ef886032754b434efcafebfd", "633f87b7520755", "10bf36e7-bc51-3d0b-53f4-6dc45a6bfaa1", "688c67e6d108e620ce9bb6575b733815b8c919fb", "76263e599f02ef886032754b434efcafebfd.00000000000000.00000000000000.633f87b7520755.00000000000000.00000000000000")]
    [InlineData("test-user", "a8191118ede3d7a1", "cef574988d2d119376bae97c2e2bccf5367b", "e6d7cc314d98a1", "4ce9a6cd-163e-e465-ad3b-0ad749342c00", "b304eb5100c4e5d69a82bed523c3dca78290b15f", "cef574988d2d119376bae97c2e2bccf5367b.00000000000000.00000000000000.e6d7cc314d98a1.00000000000000.00000000000000")]
    public void Identity_from_username_matches_upstream_vectors(
        string username, string androidId, string f1, string f4, string deviceId, string hwHash, string legacyGuid)
    {
        var identity = AppleFairPlayIdentity.IdentityFromUsername(username);
        var wantF2 = AppleFairPlayIdentity.F2FromAndroidId(androidId);
        Assert.NotEqual(AppleFairPlayGuid.DefaultF2, wantF2);
        Assert.Equal(14, wantF2.Length);

        var segments = AppleFairPlayGuid.ParseGuid(identity.Guid);
        Assert.Equal(f1, segments.F1);
        Assert.Equal(f4, segments.F4);
        Assert.Equal(wantF2, segments.F2);
        Assert.Equal(androidId, identity.AndroidId);
        Assert.Equal(deviceId, identity.DeviceId);
        Assert.Equal(f1 + "." + wantF2 + ".00000000000000." + f4 + ".00000000000000.00000000000000", identity.Guid);

        Assert.True(AppleFairPlayIdentity.TryGetGuidF2(identity.Guid, out var gotF2));
        Assert.Equal(wantF2, gotF2);

        var legacy = AppleFairPlayIdentity.IdentityFromUsernameWithF2(username, AppleFairPlayGuid.DefaultF2);
        Assert.Equal(legacyGuid, legacy.Guid);

        Assert.Equal(hwHash, Convert.ToHexString(identity.GetHardwareHash()).ToLowerInvariant());
    }

    [Fact]
    public void Android_user_agent_normalization_matches_upstream()
    {
        Assert.Equal(
            "Music/6.0 Android/13 model/Pixel 7 build/TQ3A.230805.001 (dt:66)",
            AppleFairPlayIdentity.NormalizeAndroidUserAgent("Music/6.0 Android/13 model/Pixel 7 build/TQ3A.230805.001 (dt:65) "));
        Assert.Equal(
            "CustomAgent/1.0 (dt:65)",
            AppleFairPlayIdentity.NormalizeAndroidUserAgent("CustomAgent/1.0 (dt:65)"));
        Assert.All(
            AppleFairPlayIdentity.AndroidDeviceModels,
            model => Assert.Equal("66", model.Dt));

        var model = AppleFairPlayIdentity.AndroidDeviceModelFor("4b83c5e60a33f2d6");
        Assert.Equal(
            $"Music/6.0 Android/{model.OsVersion} model/{model.Model} build/{model.Build} (dt:{model.Dt})",
            AppleFairPlayIdentity.AndroidUserAgent("4b83c5e60a33f2d6"));
        Assert.Equal(
            $"<{model.Model}> <Android;{model.OsVersion};{model.Build}> <com.apple.AuthKit/1 (com.apple.android.music/6.0)>",
            AppleFairPlayIdentity.AndroidClientInfo("4b83c5e60a33f2d6"));
    }

    [Fact]
    public void Invalid_android_ids_and_segments_are_rejected()
    {
        Assert.Throws<ArgumentException>(() => AppleFairPlayGuid.BuildGuid("XYZ", "", ""));
        Assert.Throws<ArgumentException>(() => AppleFairPlayGuid.BuildGuid("4b83c5e60a33f2d", "", ""));
        Assert.Throws<ArgumentException>(() => AppleFairPlayGuid.BuildGuid("4b83c5e60a33f2d6", "short", ""));
        Assert.Throws<ArgumentException>(() => AppleFairPlayGuid.ParseGuid("a.b.c"));
        Assert.Throws<ArgumentException>(() => AppleFairPlayIdentity.AndroidIdFromUsername(""));
        Assert.Throws<ArgumentException>(() => AppleFairPlayIdentity.BuildIdentity("4B83C5E60A33F2D6", "", ""));
    }

    [Fact]
    public void Key_decrypts_aligned_prefix_and_leaves_tail()
    {
        var keyBytes = Enumerable.Range(0, 16).Select(i => (byte)i).ToArray();
        var ivBytes = Enumerable.Range(16, 16).Select(i => (byte)i).ToArray();
        var plaintext = Encoding.ASCII.GetBytes("0123456789ABCDEF0123456789ABCDEF-tail!");

        byte[] Encrypt(byte[] data)
        {
            using var aes = Aes.Create();
            aes.Key = keyBytes;
            aes.IV = ivBytes;
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.None;
            using var encryptor = aes.CreateEncryptor();
            return encryptor.TransformFinalBlock(data, 0, 32);
        }

        var sample = Encrypt(plaintext).Concat(Encoding.ASCII.GetBytes("-tail!")).ToArray();
        var key = new AppleFairPlayKey(keyBytes, ivBytes);
        key.DecryptSample(sample);
        Assert.Equal(plaintext, sample);
    }

    [Fact]
    public void Key_marshal_round_trips_binary_and_json()
    {
        var keyBytes = Enumerable.Range(0, 16).Select(i => (byte)(i * 3)).ToArray();
        var ivBytes = Enumerable.Range(0, 16).Select(i => (byte)(255 - i)).ToArray();
        var key = new AppleFairPlayKey(keyBytes, ivBytes);

        var binary = AppleFairPlayKey.UnmarshalKey(key.MarshalBinary());
        Assert.Equal(keyBytes, binary.KeyBytes);
        Assert.Equal(ivBytes, binary.IvBytes);

        var json = Encoding.UTF8.GetBytes(
            $"{{\"key\":\"{Convert.ToBase64String(keyBytes).TrimEnd('=')}\",\"iv\":\"{Convert.ToBase64String(ivBytes)}\"}}");
        var fromJson = AppleFairPlayKey.UnmarshalKey(json);
        Assert.Equal(keyBytes, fromJson.KeyBytes);
        Assert.Equal(ivBytes, fromJson.IvBytes);

        Assert.Throws<ArgumentException>(() => new AppleFairPlayKey(new byte[15], ivBytes));
        Assert.Throws<ArgumentException>(() => new AppleFairPlayKey(keyBytes, new byte[17]));
    }
}
