using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using DeezSpoTag.Services.Download.Apple.FairPlay;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Vectors ported from amcore-hiro-go v1.2.0 fairplay/sbsync_test.go,
/// fairplay/dispatch_test.go, and internal/plist behavior.
/// </summary>
public sealed class AppleFairPlaySbsyncTest
{
    [Fact]
    public void Sbsync_parity_keys_packet_and_decrypt()
    {
        const ulong dsid = 0x3E843A243;
        var mid18 = Convert.FromHexString("3b28f739c3319708347dde1836c1ab6eb66a");
        var in60 = Convert.FromHexString("dd61854cd4fb516f8730127ea7349bc41117d0ff5ef0b1619a99642e3444fddb9605dad7b298b01a632298e58850b4ea8769dfd0df0e68a010d2cfa3");
        var ctx = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 };
        var n4 = new byte[] { 0x11, 0x22, 0x33, 0x44 };
        var t8 = Enumerable.Range(0, 48).Select(i => (byte)(i * 7 + 3)).ToArray();
        var t9 = Convert.FromHexString("0000000000000000000000006b14b636");
        var t10 = Convert.FromHexString("0000000432d0d3a3d82c81e42e3a3b6ceef70ceae324099486c37d74dcf3e3c8f612628bf43f4dcd472cd2db2c8ddc4b97a709b5a0dd1d86668d6f41861e33f8676812a8118f612a533f4c9bb9605a7c4173c7b6cce775d14dde661b3fefa97304e35a66290f46");
        var t11 = Convert.FromHexString("000000006b3c4334");

        var (h20, macKey, rawK16) = AppleFairPlaySbsync.DeriveKeys(ctx, dsid, mid18);
        Assert.Equal("d3d60b98551d0048581e800bd982d39aec6ae5f6", Convert.ToHexString(h20).ToLowerInvariant());
        Assert.Equal("fa5d8a63a73c8cb5acc47d44d01bdd3f2a10c337", Convert.ToHexString(macKey).ToLowerInvariant());
        Assert.Equal("f49adb7bfe8a0577f8d7b7e9c3a06aa5", Convert.ToHexString(rawK16).ToLowerInvariant());

        // Pads sized paddedLen-defaultVLen filled with byte(i+1), like upstream.
        int[][] specLens =
        [
            [16, 4], [16, 8], [16, 4], [16, 4], [16, 4], [16, 8], [64, 60],
            [16, 4], [64, 48], [32, 16], [112, 103], [16, 8], [32, 16], [16, 12],
        ];
        var pads = specLens
            .Select((spec, i) => Enumerable.Repeat((byte)(i + 1), spec[0] - spec[1]).ToArray())
            .ToList();

        var packet = AppleFairPlaySbsync.GenerateSbsync(dsid, AppleFairPlaySbsync.SyncTypeTrack, in60, mid18,
            new AppleFairPlaySbsyncOptions
            {
                Context = ctx,
                Timestamp = 1700000000,
                Nonce4 = n4,
                Tlv8 = t8,
                Tlv9 = t9,
                Tlv10 = t10,
                Tlv11 = t11,
                TlvPads = pads,
            });
        Assert.Equal(
            "5b19aceff57ced4eb1b2eb487dd9ba2de150868d6540875451666b39cfe94eb2",
            Convert.ToHexString(SHA256.HashData(packet)).ToLowerInvariant());

        var decoded = AppleFairPlaySbsync.DecryptSbsync(packet, dsid, mid18);
        Assert.True(decoded.HeaderOk);
        Assert.True(decoded.MacOk);
        Assert.Equal(14, decoded.Tlvs.Count);
        Assert.All(decoded.Tlvs, tlv => Assert.True(tlv.TagOk));
    }

    [Fact]
    public void Sbsync_dynamic_round_trip()
    {
        var mid18 = AppleFairPlaySbsync.MachineId18FromGuid(
            "2c3362d531abd4c8b7ad8024e64f1d0a63ca.00000000000000.00000000000000.56630dc1f5028e.00000000000000.00000000000000");
        var in60 = Enumerable.Range(1, 60).Select(i => (byte)i).ToArray();
        var packet = AppleFairPlaySbsync.GenerateSbsync(1234567890, AppleFairPlaySbsync.SyncTypeTrack, in60, mid18);
        var decoded = AppleFairPlaySbsync.DecryptSbsync(packet, 1234567890, mid18);
        Assert.True(decoded.HeaderOk);
        Assert.True(decoded.MacOk);
        Assert.Equal(14, decoded.Tlvs.Count);
        Assert.Equal(in60, decoded.Tlvs[6].Value);
    }

    [Fact]
    public void Dispatch_amd_clock_retryable_cases()
    {
        Assert.True(AppleFairPlayDispatch.IsAmdClockRetryable(new Dictionary<string, object?>
        {
            ["m-allowed"] = false,
            ["customerMessage"] = "AMD-Action:subPlaybackDispatch:SM",
        }));
        Assert.False(AppleFairPlayDispatch.IsAmdClockRetryable(new Dictionary<string, object?>
        {
            ["m-allowed"] = false,
            ["failureType"] = "5113",
            ["customerMessage"] = "AMD-Action:subPlaybackDispatch:SM",
        }));
        Assert.False(AppleFairPlayDispatch.IsAmdClockRetryable(new Dictionary<string, object?>
        {
            ["m-allowed"] = true,
            ["customerMessage"] = "AMD-Action:subPlaybackDispatch:SM",
        }));
        Assert.False(AppleFairPlayDispatch.IsAmdClockRetryable(new Dictionary<string, object?>
        {
            ["m-allowed"] = false,
            ["customerMessage"] = "AMD-Action:subPlaybackDispatch:SM",
            ["songList"] = new List<object?> { new Dictionary<string, object?> { ["hls-playlist-url"] = "https://example/master.m3u8" } },
        }));
    }

    [Fact]
    public void Dispatch_format_failure_cases()
    {
        var msg = AppleFairPlayDispatch.FormatDispatchFailure(new Dictionary<string, object?>
        {
            ["m-allowed"] = false,
            ["customerMessage"] = "AMD-Action:subPlaybackDispatch:SM",
        }, "no url");
        Assert.Contains("m-allowed=false", msg);
        Assert.Contains("customerMessage=AMD-Action:subPlaybackDispatch:SM", msg);
        Assert.Contains("clock synchronization", msg);

        var msg5113 = AppleFairPlayDispatch.FormatDispatchFailure(new Dictionary<string, object?>
        {
            ["failureType"] = "5113",
            ["dialog"] = new Dictionary<string, object?>
            {
                ["message"] = "Subscription Required",
                ["explanation"] = "Join Apple Music to listen.",
            },
        }, "no url");
        Assert.Contains("failureType=5113", msg5113);
        Assert.Contains("dialog=Subscription Required — Join Apple Music to listen.", msg5113);
        Assert.Contains("active subscription", msg5113);

        Assert.Equal("fallback msg", AppleFairPlayDispatch.FormatDispatchFailure(
            new Dictionary<string, object?> { ["status"] = 0L }, "fallback msg"));
    }

    [Fact]
    public void Dispatch_body_round_trips_through_plist()
    {
        var body = AppleFairPlayDispatch.BuildDispatchBody(
            "2c3362d531abd4c8b7ad8024e64f1d0a63ca.00000000000000.00000000000000.56630dc1f5028e.00000000000000.00000000000000",
            "1479599888",
            [1, 2, 3, 4],
            null);
        var text = System.Text.Encoding.UTF8.GetString(body);
        Assert.Contains("salableAdamId", text);
        Assert.Contains("SUBS", text);

        var doc = AppleFairPlayPlist.UnmarshalXmlDict(body);
        Assert.Equal("S", doc["productType"]);
        Assert.Equal("SUBS", doc["pricingParameters"]);
        var guid = Assert.IsType<string>(doc["guid"]);
        Assert.StartsWith("2c3362d531abd4c8b7ad8024e64f1d0a63ca.", guid);
        Assert.Equal(Convert.ToBase64String([1, 2, 3, 4]), doc["sbsync"]);
    }

    [Fact]
    public void Dispatch_playlist_url_and_ckc_extraction()
    {
        var doc = new Dictionary<string, object?>
        {
            ["songList"] = new List<object?>
            {
                new Dictionary<string, object?>
                {
                    ["mp-hls-playlist-url"] = "https://example/master.m3u8",
                    ["ckc"] = Convert.ToBase64String([9, 8, 7]),
                },
            },
        };
        Assert.Equal("https://example/master.m3u8", AppleFairPlayDispatch.DispatchPlaylistUrl(doc));
        Assert.Equal(new byte[] { 9, 8, 7 }, AppleFairPlayDispatch.DispatchCkc(doc));
        Assert.Throws<InvalidOperationException>(
            () => AppleFairPlayDispatch.DispatchPlaylistUrl(new Dictionary<string, object?>()));
    }
}
