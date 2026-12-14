using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using DeezSpoTag.Services.Download.Apple;
using DeezSpoTag.Services.Download.Apple.FairPlay;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Synthetic fragmented-MP4 fixture exercising init stripping, senc removal,
/// trun offset adjustment, and FairPlay CBCS aligned-prefix decryption.
/// </summary>
public sealed class AppleMp4SampleDecryptorTest
{
    private static byte[] Box(string type, params byte[][] payloads)
    {
        var payload = payloads.SelectMany(p => p).ToArray();
        var output = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(0, 4), (uint)output.Length);
        Encoding.ASCII.GetBytes(type).CopyTo(output.AsSpan(4, 4));
        payload.CopyTo(output.AsSpan(8));
        return output;
    }

    private static byte[] Be32(uint value) => BitConverter.GetBytes(value).Reverse().ToArray();
    private static byte[] Be32s(int value) => Be32((uint)value);

    private static byte[] CbcEncrypt(byte[] key, byte[] iv, byte[] data)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;
        using var encryptor = aes.CreateEncryptor();
        return encryptor.TransformFinalBlock(data, 0, data.Length);
    }

    [Fact]
    public void Decrypts_cbcs_fragments_and_strips_encryption_metadata()
    {
        var key = Enumerable.Range(0, 16).Select(i => (byte)(i + 1)).ToArray();
        var iv = Enumerable.Range(16, 16).Select(i => (byte)i).ToArray();

        // Plaintext samples: ALAC-plausible first bytes (element 0, instance 0, unused 0).
        var sample1Plain = new byte[32];
        for (var i = 3; i < sample1Plain.Length; i++)
        {
            sample1Plain[i] = (byte)(0x40 + i);
        }

        var sample2Plain = new byte[20];
        for (var i = 3; i < sample2Plain.Length; i++)
        {
            sample2Plain[i] = (byte)(0x60 + i);
        }

        var sample1Cipher = CbcEncrypt(key, iv, sample1Plain);
        var sample2Cipher = CbcEncrypt(key, iv, sample2Plain[..16]).Concat(sample2Plain[16..]).ToArray();

        // Init segment: ftyp + moov(trak(enca+sinf), mvex(trex)).
        var ftyp = Box("ftyp", Encoding.ASCII.GetBytes("isom"), Be32(0), Encoding.ASCII.GetBytes("isomiso6"));
        var tkhd = new byte[92];
        BinaryPrimitives.WriteUInt32BigEndian(tkhd.AsSpan(12, 4), 1);
        var tenc = new byte[24];
        tenc[6] = 0; // per-sample IV size 0
        var sinf = Box("sinf",
            Box("frma", Encoding.ASCII.GetBytes("alac")),
            Box("schm", Be32(0), Encoding.ASCII.GetBytes("cbcs"), Be32(0)),
            Box("schi", Box("tenc", tenc)));
        var enca = Box("enca", new byte[28], sinf);
        var stsd = Box("stsd", Be32(0), Be32(1), enca);
        var stbl = Box("stbl", stsd);
        var minf = Box("minf", stbl);
        var mdia = Box("mdia", Box("mdhd", new byte[32]), minf);
        var trak = Box("trak", Box("tkhd", tkhd), mdia);
        var trex = Box("trex", Be32(0), Be32(1), Be32(1), Be32(0), Be32(0), Be32(0));
        var moov = Box("moov", Box("mvhd", new byte[100]), trak, Box("mvex", trex));

        // Fragment: moof(mfhd, traf(tfhd, trun, senc)) + mdat.
        byte[] BuildMoof(int trunDataOffset)
        {
            var tfhd = Box("tfhd", Be32(0x020000), Be32(1));
            var trun = Box("trun",
                Be32(0x000201), Be32(2), Be32s(trunDataOffset), Be32(32), Be32(20));
            var senc = Box("senc", Be32(0), Be32(2), new byte[32]);
            var traf = Box("traf", tfhd, trun, senc);
            return Box("moof", Box("mfhd", Be32(0), Be32(1)), traf);
        }

        var moofSize = BuildMoof(0).Length;
        var moof = BuildMoof(moofSize + 8); // trun data-offset relative to moof start
        var mdat = Box("mdat", sample1Cipher, sample2Cipher);
        var encrypted = ftyp.Concat(moov).Concat(moof).Concat(mdat).ToArray();

        var fairPlayKey = new AppleFairPlayKey(key, iv);
        var output = AppleMp4SampleDecryptor.DecryptBytes(encrypted, fairPlayKey);

        var outputText = Encoding.ASCII.GetString(output);
        Assert.DoesNotContain("sinf", outputText);
        Assert.DoesNotContain("senc", outputText);
        Assert.Contains("alac", outputText);
        Assert.Contains(sample1Plain, output);
        Assert.Contains(sample2Plain, output);

        // trun data-offset must shrink by the removed senc box size (8 + 40).
        var moofIndex = outputText.IndexOf("moof", StringComparison.Ordinal);
        var moofLength = (int)BinaryPrimitives.ReadUInt32BigEndian(output.AsSpan(moofIndex - 4, 4));
        var trunIndex = outputText.IndexOf("trun", StringComparison.Ordinal);
        var dataOffset = BinaryPrimitives.ReadInt32BigEndian(output.AsSpan(trunIndex + 12, 4));
        Assert.Equal(moofLength + 8, dataOffset);
    }

    [Fact]
    public void Wrong_key_fails_plausibility_check()
    {
        var key = Enumerable.Range(0, 16).Select(i => (byte)(i + 1)).ToArray();
        var iv = Enumerable.Range(16, 16).Select(i => (byte)i).ToArray();
        var samplePlain = new byte[32];
        samplePlain[3] = 0x41;
        var sampleCipher = CbcEncrypt(key, iv, samplePlain);

        var ftyp = Box("ftyp", Encoding.ASCII.GetBytes("isom"), Be32(0), Encoding.ASCII.GetBytes("isomiso6"));
        var tkhd = new byte[92];
        BinaryPrimitives.WriteUInt32BigEndian(tkhd.AsSpan(12, 4), 1);
        var tenc = new byte[24];
        var sinf = Box("sinf",
            Box("frma", Encoding.ASCII.GetBytes("alac")),
            Box("schm", Be32(0), Encoding.ASCII.GetBytes("cbcs"), Be32(0)),
            Box("schi", Box("tenc", tenc)));
        var enca = Box("enca", new byte[28], sinf);
        var trak = Box("trak", Box("tkhd", tkhd),
            Box("mdia", Box("mdhd", new byte[32]),
                Box("minf", Box("stbl", Box("stsd", Be32(0), Be32(1), enca)))));
        var trex = Box("trex", Be32(0), Be32(1), Be32(1), Be32(0), Be32(0), Be32(0));
        var moov = Box("moov", Box("mvhd", new byte[100]), trak, Box("mvex", trex));

        byte[] BuildMoof(int trunDataOffset)
        {
            var tfhd = Box("tfhd", Be32(0x020000), Be32(1));
            var trun = Box("trun", Be32(0x000201), Be32(1), Be32s(trunDataOffset), Be32(32));
            var traf = Box("traf", tfhd, trun, Box("senc", Be32(0), Be32(1), new byte[16]));
            return Box("moof", Box("mfhd", Be32(0), Be32(1)), traf);
        }

        var moofSize = BuildMoof(0).Length;
        var encrypted = ftyp.Concat(moov).Concat(BuildMoof(moofSize + 8)).Concat(Box("mdat", sampleCipher)).ToArray();

        var wrongKey = new AppleFairPlayKey(
            Enumerable.Range(0, 16).Select(i => (byte)(0xF0 + i)).ToArray(), iv);
        Assert.Throws<InvalidDataException>(() => AppleMp4SampleDecryptor.DecryptBytes(encrypted, wrongKey));
    }
}
