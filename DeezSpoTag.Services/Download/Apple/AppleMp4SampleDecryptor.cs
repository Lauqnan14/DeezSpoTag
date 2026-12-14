// Ported in focused form from amcore-hiro-go v1.2.0 mp4/init.go,
// mp4/decrypt.go (passthrough fragment decryption), and mp4/plausible.go.
// SyngUp/amcore-hiro-go commit b7345e4325ddd281b621d4f9f2cde5058dc361b0.
// Modified 2026-12-12: translated from Go to C# for DeezSpoTag's file-based
// Apple download pipeline (init stripping, senc/saiz/saio/pssh removal,
// trun offset adjustment, FairPlay CBCS aligned-prefix sample decryption,
// and first-fragment plausibility checks). Upstream is licensed under the
// GNU AGPL v3; see LICENSE.amcore-hiro-go.txt in the FairPlay directory.

using System.Buffers.Binary;
using System.Text;
using DeezSpoTag.Services.Download.Apple.FairPlay;

namespace DeezSpoTag.Services.Download.Apple;

/// <summary>
/// Decrypts a concatenated fragmented MP4 (init segment plus moof/mdat
/// fragments, as produced by <see cref="AppleHlsDownloader"/>) in place
/// semantics: strips encryption metadata from the init segment, decrypts
/// each sample's 16-byte-aligned prefix with the FairPlay content key, and
/// removes per-fragment encryption boxes.
/// </summary>
public static class AppleMp4SampleDecryptor
{
    private sealed class Mp4Box
    {
        internal required string Type { get; set; }
        internal bool LargeSize { get; set; }
        internal byte[] Data { get; set; } = [];
        internal List<Mp4Box>? Children { get; set; }
        internal long Offset { get; set; }
        internal int HeaderLength => LargeSize ? 16 : 8;

        internal long SerializedSize
        {
            get
            {
                long payload = Data.Length;
                if (Children is not null)
                {
                    foreach (var child in Children)
                    {
                        payload += child.SerializedSize;
                    }
                }

                return HeaderLength + payload;
            }
        }
    }

    private sealed record InitEncryptionInfo(
        string Codec,
        string Scheme,
        byte[]? DefaultKid,
        byte PerSampleIvSize,
        byte[]? ConstantIv,
        int DefaultSampleDescriptionIndex);

    private static readonly HashSet<string> ContainerTypes = new(StringComparer.Ordinal)
    {
        "moov", "trak", "mdia", "minf", "stbl", "mvex", "moof", "traf", "edts", "dinf", "sinf", "schi",
    };

    // Never interpret these payloads as child boxes (mdat above all).
    private static readonly HashSet<string> LeafTypes = new(StringComparer.Ordinal)
    {
        "mdat", "free", "ftyp", "styp", "sidx", "mvhd", "tkhd", "mdhd", "hdlr", "vmhd", "smhd",
        "tfhd", "trun", "tfdt", "mfhd", "senc", "saiz", "saio", "pssh", "tenc", "frma", "schm",
        "trex", "stts", "stsc", "stsz", "stco", "co64", "ctts", "elst", "esds", "btrt", "pasp",
        "sbgp", "sgpd", "stss", "stsh", "uuid",
    };

    /// <summary>Decrypts an encrypted fragmented MP4 file to a plaintext file.</summary>
    public static void DecryptFile(string inputPath, string outputPath, AppleFairPlayKey key, CancellationToken cancellationToken = default)
    {
        var input = File.ReadAllBytes(inputPath);
        var output = DecryptBytes(input, key, cancellationToken);
        var directory = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllBytes(outputPath, output);
    }

    /// <summary>Decrypts encrypted fragmented-MP4 bytes and returns plaintext bytes.</summary>
    public static byte[] DecryptBytes(byte[] input, AppleFairPlayKey key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        var roots = ParseBoxes(input, 0, input.Length);
        var moov = roots.FirstOrDefault(b => b.Type == "moov")
            ?? throw new InvalidDataException("mp4: init segment has no moov box");

        var encInfo = InspectAndStripInit(moov);

        var trexDefaults = GetTrexDefaults(moov, GetTrackId(moov));
        var plausibilityChecked = false;
        foreach (var root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (root.Type != "moof")
            {
                continue;
            }

            var mdat = roots.SkipWhile(b => b != root).Skip(1).FirstOrDefault(b => b.Type == "mdat");
            if (mdat is null)
            {
                throw new InvalidDataException($"mp4: moof at offset {root.Offset} without following mdat");
            }

            var samples = DecryptFragmentSamples(root, mdat, trexDefaults, key);
            if (!plausibilityChecked && samples.Count > 0)
            {
                CheckPlausibility(encInfo.Codec, samples);
                plausibilityChecked = true;
            }

            StripMoofEncryption(root);
        }

        using var stream = new MemoryStream();
        foreach (var root in roots)
        {
            SerializeBox(stream, root);
        }

        return stream.ToArray();
    }

    private static void CheckPlausibility(string codec, List<byte[]> samples)
    {
        var normalized = codec.Trim().ToLowerInvariant();
        Func<byte[], bool>? predicate = normalized switch
        {
            "alac" => PlausibleAlac,
            "aac" or "mp4a" or "aac-lc" or "aac-he" or "he-aac" => PlausibleAac,
            _ => null,
        };
        if (predicate is null)
        {
            return;
        }

        var checkedCount = 0;
        foreach (var sample in samples)
        {
            if (checkedCount >= 8)
            {
                break;
            }

            if (sample.Length < 16)
            {
                continue;
            }

            if (!predicate(sample))
            {
                throw new InvalidDataException("mp4: decrypted samples failed plausibility check");
            }

            checkedCount++;
        }
    }

    private static bool PlausibleAlac(byte[] sample)
    {
        if (sample.Length < 3)
        {
            return false;
        }

        var element = sample[0] >> 5;
        var instance = (sample[0] >> 1) & 0xF;
        var unused = ((sample[0] & 1) << 11) | (sample[1] << 3) | (sample[2] >> 5);
        return (element is 0 or 1) && instance == 0 && unused == 0;
    }

    private static bool PlausibleAac(byte[] sample)
    {
        if (sample.Length < 1)
        {
            return false;
        }

        var element = sample[0] >> 5;
        var instance = (sample[0] >> 1) & 0xF;
        return element is 0 or 1 && instance == 0;
    }

    // ---- Box parsing ----

    private static List<Mp4Box> ParseBoxes(byte[] data, int start, int end)
    {
        var boxes = new List<Mp4Box>();
        var offset = start;
        while (offset < end)
        {
            var box = ParseBox(data, offset, end);
            boxes.Add(box);
            offset = (int)(box.Offset + box.SerializedSize);
        }

        if (offset != end)
        {
            throw new InvalidDataException("mp4: box chain does not tile its parent");
        }

        return boxes;
    }

    private static Mp4Box ParseBox(byte[] data, int offset, int end)
    {
        if (offset + 8 > end)
        {
            throw new InvalidDataException("mp4: truncated box header");
        }

        var size32 = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4));
        var type = Encoding.ASCII.GetString(data.AsSpan(offset + 4, 4));
        long size;
        var headerLength = 8;
        var largeSize = false;
        if (size32 == 1)
        {
            if (offset + 16 > end)
            {
                throw new InvalidDataException("mp4: truncated largesize box header");
            }

            size = (long)BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(offset + 8, 8));
            headerLength = 16;
            largeSize = true;
        }
        else if (size32 == 0)
        {
            size = end - offset;
        }
        else
        {
            size = size32;
        }

        if (size < headerLength || offset + size > end)
        {
            throw new InvalidDataException($"mp4: invalid box {type} size {size} at offset {offset}");
        }

        var payloadStart = offset + headerLength;
        var payloadEnd = (int)(offset + size);
        var box = new Mp4Box
        {
            Type = type,
            LargeSize = largeSize,
            Offset = offset,
        };
        if (type == "stsd")
        {
            // version/flags (4) + entry_count (4) prefix, then sample entries.
            if (payloadEnd - payloadStart < 8)
            {
                throw new InvalidDataException("mp4: truncated stsd");
            }

            box.Data = data[payloadStart..(payloadStart + 8)];
            box.Children = ParseSampleEntries(data, payloadStart + 8, payloadEnd);
        }
        else if (type == "meta")
        {
            if (payloadEnd - payloadStart < 4)
            {
                throw new InvalidDataException("mp4: truncated meta");
            }

            box.Data = data[payloadStart..(payloadStart + 4)];
            box.Children = ParseBoxes(data, payloadStart + 4, payloadEnd);
        }
        else if (!LeafTypes.Contains(type) && ContainerTypes.Contains(type))
        {
            box.Data = [];
            box.Children = ParseBoxes(data, payloadStart, payloadEnd);
        }
        else if (!LeafTypes.Contains(type)
            && TryParseChildren(data, payloadStart, payloadEnd, out var children))
        {
            box.Data = [];
            box.Children = children;
        }
        else
        {
            box.Data = data[payloadStart..payloadEnd];
        }

        return box;
    }

    private static bool TryParseChildren(byte[] data, int start, int end, out List<Mp4Box> children)
    {
        children = [];
        var offset = start;
        try
        {
            while (offset < end)
            {
                var child = ParseBoxShallow(data, offset, end);
                children.Add(child);
                offset = (int)(child.Offset + child.SerializedSize);
            }
        }
        catch (InvalidDataException)
        {
            children = [];
            return false;
        }

        return offset == end && children.Count > 0;
    }

    // Shallow parse used only for tiling validation of potential containers.
    private static Mp4Box ParseBoxShallow(byte[] data, int offset, int end)
    {
        if (offset + 8 > end)
        {
            throw new InvalidDataException("mp4: truncated box header");
        }

        var size32 = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4));
        var type = Encoding.ASCII.GetString(data.AsSpan(offset + 4, 4));
        long size;
        var headerLength = 8;
        var largeSize = false;
        if (size32 == 1)
        {
            size = (long)BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(offset + 8, 8));
            headerLength = 16;
            largeSize = true;
        }
        else if (size32 == 0)
        {
            size = end - offset;
        }
        else
        {
            size = size32;
        }

        if (size < headerLength || offset + size > end || type.Any(c => c < 0x20 || c > 0x7E))
        {
            throw new InvalidDataException($"mp4: invalid box {type} size {size} at offset {offset}");
        }

        var payloadStart = offset + headerLength;
        var payloadEnd = (int)(offset + size);
        var box = new Mp4Box { Type = type, LargeSize = largeSize, Offset = offset };
        if (ContainerTypes.Contains(type))
        {
            box.Data = [];
            box.Children = ParseBoxes(data, payloadStart, payloadEnd);
        }
        else
        {
            box.Data = data[payloadStart..payloadEnd];
        }

        return box;
    }

    private static List<Mp4Box> ParseSampleEntries(byte[] data, int start, int end)
    {
        var entries = new List<Mp4Box>();
        var offset = start;
        while (offset < end)
        {
            var entryStart = offset;
            if (offset + 8 > end)
            {
                throw new InvalidDataException("mp4: truncated sample entry");
            }

            var size32 = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4));
            var type = Encoding.ASCII.GetString(data.AsSpan(offset + 4, 4));
            long size;
            var headerLength = 8;
            var largeSize = false;
            if (size32 == 1)
            {
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(offset + 8, 8));
                headerLength = 16;
                largeSize = true;
            }
            else
            {
                size = size32;
            }

            if (size < headerLength || offset + size > end)
            {
                throw new InvalidDataException($"mp4: invalid sample entry {type} size {size}");
            }

            var entryEnd = (int)(offset + size);
            var payloadStart = offset + headerLength;
            var entry = new Mp4Box { Type = type, LargeSize = largeSize, Offset = offset };
            if (TryFindEntryChildren(data, payloadStart, entryEnd, out var fixedLength, out var children))
            {
                entry.Data = data[payloadStart..(payloadStart + fixedLength)];
                entry.Children = children;
            }
            else
            {
                entry.Data = data[payloadStart..entryEnd];
                entry.Children = null;
            }

            entries.Add(entry);
            offset = entryEnd;
            _ = entryStart;
        }

        return entries;
    }

    private static bool TryFindEntryChildren(
        byte[] data, int payloadStart, int entryEnd, out int fixedLength, out List<Mp4Box> children)
    {
        // Sample entries carry a format-specific fixed header before child
        // boxes. Accept the smallest offset (>= 8) whose box chain tiles the
        // remainder exactly; prefer a chain containing a sinf box.
        for (var candidate = payloadStart + 8; candidate < entryEnd; candidate++)
        {
            if (!TryParseBoxesQuiet(data, candidate, entryEnd, out var parsed))
            {
                continue;
            }

            if (parsed.Any(b => b.Type == "sinf"))
            {
                fixedLength = candidate - payloadStart;
                children = parsed;
                return true;
            }
        }

        for (var candidate = payloadStart + 8; candidate < entryEnd; candidate++)
        {
            if (TryParseBoxesQuiet(data, candidate, entryEnd, out var parsed) && parsed.Count > 0)
            {
                fixedLength = candidate - payloadStart;
                children = parsed;
                return true;
            }
        }

        fixedLength = 0;
        children = [];
        return false;
    }

    private static bool TryParseBoxesQuiet(byte[] data, int start, int end, out List<Mp4Box> boxes)
    {
        boxes = [];
        var offset = start;
        try
        {
            while (offset < end)
            {
                var box = ParseBoxShallow(data, offset, end);
                boxes.Add(box);
                offset = (int)(box.Offset + box.SerializedSize);
            }
        }
        catch (InvalidDataException)
        {
            return false;
        }

        return offset == end;
    }

    private static void SerializeBox(Stream stream, Mp4Box box)
    {
        var size = box.SerializedSize;
        Span<byte> header = stackalloc byte[16];
        if (box.LargeSize)
        {
            BinaryPrimitives.WriteUInt32BigEndian(header, 1);
            Encoding.ASCII.GetBytes(box.Type).CopyTo(header[4..]);
            BinaryPrimitives.WriteUInt64BigEndian(header[8..], (ulong)size);
            stream.Write(header[..16]);
        }
        else
        {
            BinaryPrimitives.WriteUInt32BigEndian(header, (uint)size);
            Encoding.ASCII.GetBytes(box.Type).CopyTo(header[4..]);
            stream.Write(header[..8]);
        }

        if (box.Data.Length > 0)
        {
            stream.Write(box.Data);
        }

        if (box.Children is not null)
        {
            foreach (var child in box.Children)
            {
                SerializeBox(stream, child);
            }
        }
    }

    // ---- Init segment handling ----

    private static Mp4Box? FindChild(Mp4Box box, string type)
        => box.Children?.FirstOrDefault(c => c.Type == type);

    private static IEnumerable<Mp4Box> FindChildren(Mp4Box box, string type)
        => box.Children?.Where(c => c.Type == type) ?? [];

    private static uint GetTrackId(Mp4Box moov)
    {
        var trak = FindChild(moov, "trak");
        var tkhd = trak is null ? null : FindChild(trak, "tkhd");
        if (tkhd is null || tkhd.Data.Length < 16)
        {
            return 0;
        }

        var version = tkhd.Data[0];
        return version == 1
            ? BinaryPrimitives.ReadUInt32BigEndian(tkhd.Data.AsSpan(20, 4))
            : BinaryPrimitives.ReadUInt32BigEndian(tkhd.Data.AsSpan(12, 4));
    }

    private static InitEncryptionInfo InspectAndStripInit(Mp4Box moov)
    {
        var defaultDescIndex = 1;
        var trex = FindTrex(moov, GetTrackId(moov));
        if (trex is not null && trex.Data.Length >= 12)
        {
            var descIndex = (int)BinaryPrimitives.ReadUInt32BigEndian(trex.Data.AsSpan(8, 4));
            if (descIndex > 0)
            {
                defaultDescIndex = descIndex;
            }
        }

        var info = new InitEncryptionInfo(string.Empty, string.Empty, null, 0, null, defaultDescIndex);
        string codec = string.Empty;
        string scheme = string.Empty;
        byte[]? defaultKid = null;
        byte perSampleIvSize = 0;
        byte[]? constantIv = null;

        foreach (var trak in FindChildren(moov, "trak"))
        {
            var mdia = FindChild(trak, "mdia");
            var minf = mdia is null ? null : FindChild(mdia, "minf");
            var stbl = minf is null ? null : FindChild(minf, "stbl");
            if (stbl is null)
            {
                continue;
            }

            var stsd = FindChild(stbl, "stsd");
            if (stsd?.Children is not null)
            {
                foreach (var entry in stsd.Children)
                {
                    var sinf = entry.Children?.FirstOrDefault(c => c.Type == "sinf");
                    if (sinf is null)
                    {
                        continue;
                    }

                    var frma = FindChild(sinf, "frma");
                    var originalFormat = frma is not null && frma.Data.Length >= 4
                        ? Encoding.ASCII.GetString(frma.Data.AsSpan(0, 4))
                        : string.Empty;
                    if (originalFormat.Length == 4)
                    {
                        entry.Type = originalFormat;
                        if (codec.Length == 0)
                        {
                            codec = originalFormat;
                        }
                    }

                    var schm = FindChild(sinf, "schm");
                    if (schm is not null && schm.Data.Length >= 8)
                    {
                        scheme = Encoding.ASCII.GetString(schm.Data.AsSpan(4, 4));
                    }

                    var schi = FindChild(sinf, "schi");
                    var tenc = schi is null ? null : FindChild(schi, "tenc");
                    if (tenc is not null && tenc.Data.Length >= 24)
                    {
                        perSampleIvSize = tenc.Data[6];
                        defaultKid = tenc.Data[7..23];
                        if (tenc.Data[0] >= 1 && tenc.Data.Length > 24)
                        {
                            var ivSize = tenc.Data[23];
                            if (ivSize > 0 && tenc.Data.Length >= 24 + ivSize)
                            {
                                constantIv = tenc.Data[24..(24 + ivSize)];
                            }
                        }
                    }

                    entry.Children?.RemoveAll(c => c.Type == "sinf");
                }

                // Collapse duplicate entries to the first and normalize counts.
                if (stsd.Children.Count > 1)
                {
                    stsd.Children = stsd.Children.Take(1).ToList();
                }

                if (stsd.Data.Length >= 8)
                {
                    BinaryPrimitives.WriteUInt32BigEndian(stsd.Data.AsSpan(4, 4), 1);
                }
            }

            // Strip encryption sample groups, preserving other groups (e.g. roll).
            stbl.Children?.RemoveAll(child =>
                child.Type is "sbgp" or "sgpd"
                && child.Data.Length >= 8
                && Encoding.ASCII.GetString(child.Data.AsSpan(4, 4)) is "seig" or "seam");
        }

        moov.Children?.RemoveAll(c => c.Type == "pssh");

        foreach (var trak in FindChildren(moov, "trak"))
        {
            var trackId = GetTrackId(trak);
            var trexBox = FindTrex(moov, trackId);
            if (trexBox is not null && trexBox.Data.Length >= 12)
            {
                BinaryPrimitives.WriteUInt32BigEndian(trexBox.Data.AsSpan(8, 4), 1);
            }
        }

        return info with
        {
            Codec = codec,
            Scheme = scheme,
            DefaultKid = defaultKid,
            PerSampleIvSize = perSampleIvSize,
            ConstantIv = constantIv,
        };
    }

    private static Mp4Box? FindTrex(Mp4Box moov, uint trackId)
    {
        var mvex = FindChild(moov, "mvex");
        if (mvex?.Children is null)
        {
            return null;
        }

        var trexs = mvex.Children.Where(c => c.Type == "trex").ToList();
        return trexs.FirstOrDefault(t => t.Data.Length >= 8
            && BinaryPrimitives.ReadUInt32BigEndian(t.Data.AsSpan(4, 4)) == trackId)
            ?? trexs.FirstOrDefault();
    }

    private static (uint DefaultDuration, uint DefaultSize, uint DefaultFlags) GetTrexDefaults(Mp4Box moov, uint trackId)
    {
        var trex = FindTrex(moov, trackId);
        if (trex is null || trex.Data.Length < 24)
        {
            return (0, 0, 0);
        }

        return (
            BinaryPrimitives.ReadUInt32BigEndian(trex.Data.AsSpan(12, 4)),
            BinaryPrimitives.ReadUInt32BigEndian(trex.Data.AsSpan(16, 4)),
            BinaryPrimitives.ReadUInt32BigEndian(trex.Data.AsSpan(20, 4)));
    }

    // ---- Fragment handling ----

    private static List<byte[]> DecryptFragmentSamples(
        Mp4Box moof, Mp4Box mdat,
        (uint DefaultDuration, uint DefaultSize, uint DefaultFlags) trexDefaults,
        AppleFairPlayKey key)
    {
        var samples = new List<byte[]>();
        var mdatPayloadStart = mdat.Offset + mdat.HeaderLength;
        foreach (var traf in FindChildren(moof, "traf"))
        {
            var tfhd = FindChild(traf, "tfhd");
            var tfhdFlags = tfhd is not null && tfhd.Data.Length >= 4
                ? BinaryPrimitives.ReadUInt32BigEndian(tfhd.Data.AsSpan(0, 4)) & 0xFFFFFF
                : 0u;
            long baseOffset;
            if (tfhd is not null && (tfhdFlags & 0x000001) != 0 && tfhd.Data.Length >= 16)
            {
                baseOffset = (long)BinaryPrimitives.ReadUInt64BigEndian(tfhd.Data.AsSpan(8, 8));
            }
            else
            {
                baseOffset = moof.Offset;
            }

            uint tfhdDefaultDuration = 0, tfhdDefaultSize = 0, tfhdDefaultFlags = 0;
            var tfhdCursor = 8 + ((tfhdFlags & 0x000001) != 0 ? 8 : 0);
            if (tfhd is not null)
            {
                if ((tfhdFlags & 0x000002) != 0)
                {
                    tfhdCursor += 4;
                }

                if ((tfhdFlags & 0x000008) != 0 && tfhd.Data.Length >= tfhdCursor + 4)
                {
                    tfhdDefaultDuration = BinaryPrimitives.ReadUInt32BigEndian(tfhd.Data.AsSpan(tfhdCursor, 4));
                    tfhdCursor += 4;
                }

                if ((tfhdFlags & 0x000010) != 0 && tfhd.Data.Length >= tfhdCursor + 4)
                {
                    tfhdDefaultSize = BinaryPrimitives.ReadUInt32BigEndian(tfhd.Data.AsSpan(tfhdCursor, 4));
                    tfhdCursor += 4;
                }

                if ((tfhdFlags & 0x000020) != 0 && tfhd.Data.Length >= tfhdCursor + 4)
                {
                    tfhdDefaultFlags = BinaryPrimitives.ReadUInt32BigEndian(tfhd.Data.AsSpan(tfhdCursor, 4));
                }
            }

            long? cursor = null;
            foreach (var trun in FindChildren(traf, "trun"))
            {
                var trunFlags = trun.Data.Length >= 4
                    ? BinaryPrimitives.ReadUInt32BigEndian(trun.Data.AsSpan(0, 4)) & 0xFFFFFF
                    : 0u;
                var sampleCount = trun.Data.Length >= 8
                    ? (int)BinaryPrimitives.ReadUInt32BigEndian(trun.Data.AsSpan(4, 4))
                    : 0;
                var entryOffset = 8;
                long? dataOffset = null;
                if ((trunFlags & 0x000001) != 0 && trun.Data.Length >= entryOffset + 4)
                {
                    dataOffset = BinaryPrimitives.ReadInt32BigEndian(trun.Data.AsSpan(entryOffset, 4));
                    entryOffset += 4;
                }

                if ((trunFlags & 0x000004) != 0)
                {
                    entryOffset += 4;
                }

                if (dataOffset is not null)
                {
                    cursor = baseOffset + dataOffset.Value;
                }
                else if (cursor is null)
                {
                    cursor = mdatPayloadStart;
                }

                for (var i = 0; i < sampleCount; i++)
                {
                    uint duration = tfhdDefaultDuration != 0 ? tfhdDefaultDuration : trexDefaults.DefaultDuration;
                    uint size = tfhdDefaultSize != 0 ? tfhdDefaultSize : trexDefaults.DefaultSize;
                    uint flags = tfhdDefaultFlags != 0 ? tfhdDefaultFlags : trexDefaults.DefaultFlags;
                    _ = duration;
                    _ = flags;
                    if ((trunFlags & 0x000100) != 0)
                    {
                        entryOffset += 4;
                    }

                    if ((trunFlags & 0x000200) != 0 && trun.Data.Length >= entryOffset + 4)
                    {
                        size = BinaryPrimitives.ReadUInt32BigEndian(trun.Data.AsSpan(entryOffset, 4));
                    }

                    entryOffset += (trunFlags & 0x000200) != 0 ? 4 : 0;
                    if ((trunFlags & 0x000400) != 0)
                    {
                        entryOffset += 4;
                    }

                    if ((trunFlags & 0x000800) != 0)
                    {
                        entryOffset += 4;
                    }

                    var sampleStart = (int)(cursor.Value - mdatPayloadStart);
                    var sampleEnd = sampleStart + (int)size;
                    if (sampleStart < 0 || sampleEnd > mdat.Data.Length)
                    {
                        throw new InvalidDataException(
                            $"mp4: sample range [{sampleStart},{sampleEnd}) exceeds mdat payload {mdat.Data.Length}");
                    }

                    var span = mdat.Data.AsSpan(sampleStart, (int)size);
                    key.DecryptSample(span);
                    samples.Add(span.ToArray());
                    cursor += size;
                }
            }
        }

        return samples;
    }

    private static void StripMoofEncryption(Mp4Box moof)
    {
        var beforeSize = moof.SerializedSize;
        foreach (var traf in FindChildren(moof, "traf"))
        {
            traf.Children?.RemoveAll(c => c.Type is "senc" or "saiz" or "saio");
            var tfhd = FindChild(traf, "tfhd");
            if (tfhd is not null && tfhd.Data.Length >= 4)
            {
                var flags = BinaryPrimitives.ReadUInt32BigEndian(tfhd.Data.AsSpan(0, 4)) & 0xFFFFFF;
                var descOffset = 8 + ((flags & 0x000001) != 0 ? 8 : 0);
                if ((flags & 0x000002) != 0 && tfhd.Data.Length >= descOffset + 4)
                {
                    BinaryPrimitives.WriteUInt32BigEndian(tfhd.Data.AsSpan(descOffset, 4), 1);
                }
            }
        }

        moof.Children?.RemoveAll(c => c.Type == "pssh");
        var removed = (int)(beforeSize - moof.SerializedSize);
        if (removed <= 0)
        {
            return;
        }

        foreach (var traf in FindChildren(moof, "traf"))
        {
            foreach (var trun in FindChildren(traf, "trun"))
            {
                var flags = trun.Data.Length >= 4
                    ? BinaryPrimitives.ReadUInt32BigEndian(trun.Data.AsSpan(0, 4)) & 0xFFFFFF
                    : 0u;
                if ((flags & 0x000001) == 0 || trun.Data.Length < 12)
                {
                    continue;
                }

                var dataOffset = BinaryPrimitives.ReadInt32BigEndian(trun.Data.AsSpan(8, 4));
                BinaryPrimitives.WriteInt32BigEndian(trun.Data.AsSpan(8, 4), dataOffset - removed);
            }
        }
    }
}
