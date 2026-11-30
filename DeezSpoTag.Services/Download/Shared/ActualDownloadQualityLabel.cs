using TagLib;
using DeezSpoTag.Services.Download.Amazon;

namespace DeezSpoTag.Services.Download.Shared;

internal static class ActualDownloadQualityLabel
{
    public static void ApplyTo(EngineQueueItemBase payload, string filePath)
    {
        var label = Inspect(payload, filePath)?.Label;
        if (!string.IsNullOrWhiteSpace(label))
        {
            payload.Quality = label;
            return;
        }

        // Inspection can fail after the file has already been accepted, for example when promotion
        // dropped the extension TagLib needs. The delivered or requested quality is still the file
        // the queue was filed under; replacing it hides the badge.
        if (TryKeepKnownQuality(payload))
        {
            return;
        }

        if (!payload.Quality.Contains("ATMOS", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(payload.ContentType, "video", StringComparison.OrdinalIgnoreCase))
        {
            payload.Quality = "Quality unverified";
        }
    }

    private static bool TryKeepKnownQuality(EngineQueueItemBase payload)
    {
        var delivered = KnownQuality(payload.DeliveredQuality);
        var requested = KnownQuality(payload.RequestedQuality);
        if (delivered is null && requested is null && KnownQuality(payload.Quality) is null)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(payload.Quality) || IsUnverifiedQuality(payload.Quality))
        {
            payload.Quality = delivered ?? requested ?? payload.Quality;
        }

        return true;
    }

    private static string? KnownQuality(string? value)
        => string.IsNullOrWhiteSpace(value) || IsUnverifiedQuality(value) ? null : value.Trim();

    private static bool IsUnverifiedQuality(string? value)
        => string.Equals(value?.Trim(), "Quality unverified", StringComparison.OrdinalIgnoreCase);

    public static string? TryBuild(string filePath)
        => TryInspect(filePath, amazon: false)?.Label;

    public static ActualAudioQuality? Inspect(EngineQueueItemBase payload, string filePath)
        => TryInspect(filePath, payload is AmazonQueueItem);

    private static ActualAudioQuality? TryInspect(string filePath, bool amazon)
    {
        var ioPath = DeezSpoTag.Services.Download.Utils.DownloadPathResolver.ResolveIoPath(filePath);
        if (string.IsNullOrWhiteSpace(ioPath) || !System.IO.File.Exists(ioPath))
        {
            return null;
        }

        try
        {
            using var file = TagLib.File.Create(ioPath);
            var properties = file.Properties;
            var bitsPerSample = properties.BitsPerSample;
            var sampleRate = properties.AudioSampleRate;
            var bitrate = properties.AudioBitrate;
            var extension = System.IO.Path.GetExtension(ioPath);
            var codec = ResolveCodecText(properties);
            var lossy = IsLossy(extension, codec);
            ApplyFlacStreamInfoFallback(ioPath, extension, codec, ref bitsPerSample, ref sampleRate);
            var label = BuildQualityLabel(lossy, amazon, bitrate, bitsPerSample, sampleRate, extension, codec);
            return string.IsNullOrWhiteSpace(label)
                ? null
                : new ActualAudioQuality(label, bitsPerSample, sampleRate, bitrate, !lossy);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static void ApplyFlacStreamInfoFallback(
        string filePath,
        string extension,
        string codec,
        ref int bitsPerSample,
        ref int sampleRate)
    {
        if (IsFlac(extension, codec)
            && (bitsPerSample <= 0 || sampleRate <= 0)
            && TryReadFlacProperties(filePath, out var flacBitsPerSample, out var flacSampleRate))
        {
            bitsPerSample = flacBitsPerSample;
            sampleRate = flacSampleRate;
        }
    }

    private static string? BuildQualityLabel(
        bool lossy,
        bool amazon,
        int bitrate,
        int bitsPerSample,
        int sampleRate,
        string extension,
        string codec)
    {
        if (lossy)
        {
            return TryBuildLossyLabel(bitrate, extension, codec);
        }

        return amazon
            ? TryBuildAmazonLosslessLabel(bitsPerSample, sampleRate, extension, codec)
            : TryBuildLosslessLabel(bitsPerSample, sampleRate, extension, codec);
    }

    private static bool TryReadFlacProperties(
        string filePath,
        out int bitsPerSample,
        out int sampleRate)
    {
        bitsPerSample = 0;
        sampleRate = 0;

        try
        {
            using var stream = System.IO.File.OpenRead(filePath);
            Span<byte> marker = stackalloc byte[4];
            if (stream.Read(marker) != marker.Length || !marker.SequenceEqual("fLaC"u8))
            {
                return false;
            }

            while (stream.Position + 4 <= stream.Length)
            {
                Span<byte> blockHeader = stackalloc byte[4];
                if (stream.Read(blockHeader) != blockHeader.Length)
                {
                    return false;
                }

                var blockType = blockHeader[0] & 0x7F;
                var blockLength = (blockHeader[1] << 16) | (blockHeader[2] << 8) | blockHeader[3];
                if (blockLength < 0 || stream.Position + blockLength > stream.Length)
                {
                    return false;
                }

                if (blockType != 0)
                {
                    stream.Seek(blockLength, SeekOrigin.Current);
                    continue;
                }

                if (blockLength < 18)
                {
                    return false;
                }

                Span<byte> streamInfo = stackalloc byte[18];
                if (stream.Read(streamInfo) != streamInfo.Length)
                {
                    return false;
                }

                ulong packed = 0;
                for (var index = 10; index < 18; index++)
                {
                    packed = (packed << 8) | streamInfo[index];
                }

                sampleRate = (int)((packed >> 44) & 0xFFFFF);
                bitsPerSample = (int)(((packed >> 36) & 0x1F) + 1);
                return sampleRate > 0 && bitsPerSample > 0;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }

        return false;
    }

    private static string? TryBuildLosslessLabel(
        int bitsPerSample,
        int sampleRate,
        string extension,
        string codec)
    {
        if (bitsPerSample <= 0 || sampleRate <= 0)
        {
            return null;
        }

        var exact = $"{bitsPerSample}-bit/{FormatSampleRate(sampleRate)}";
        if (bitsPerSample >= 24)
        {
            return sampleRate > 96000
                ? $"Max Hi-Res ({exact})"
                : $"Hi-Res ({exact})";
        }

        if (IsFlac(extension, codec) && !IsCdLossless(bitsPerSample, sampleRate))
        {
            return $"FLAC ({exact})";
        }

        return $"CD Lossless ({exact})";
    }

    private static string? TryBuildAmazonLosslessLabel(
        int bitsPerSample,
        int sampleRate,
        string extension,
        string codec)
    {
        if (bitsPerSample <= 0 || sampleRate <= 0 || !IsFlac(extension, codec))
        {
            return TryBuildLosslessLabel(bitsPerSample, sampleRate, extension, codec);
        }

        var exact = $"{bitsPerSample}-bit/{FormatSampleRate(sampleRate)}";
        return bitsPerSample >= 24
            ? $"Ultra HD FLAC ({exact})"
            : $"HD FLAC ({exact})";
    }

    private static string? TryBuildLossyLabel(int bitrate, string extension, string codec)
    {
        if (bitrate <= 0)
        {
            return null;
        }

        if (IsAac(extension, codec))
        {
            return $"AAC-LC {bitrate} kbps";
        }

        return $"MP3 {bitrate} kbps";
    }

    private static bool IsCdLossless(int bitsPerSample, int sampleRate)
        => bitsPerSample <= 16 && sampleRate <= 44100;

    private static bool IsFlac(string extension, string codec)
        => string.Equals(extension, ".flac", StringComparison.OrdinalIgnoreCase)
           || codec.Contains("flac", StringComparison.OrdinalIgnoreCase);

    private static bool IsAac(string extension, string codec)
        => string.Equals(extension, ".m4a", StringComparison.OrdinalIgnoreCase)
           || string.Equals(extension, ".aac", StringComparison.OrdinalIgnoreCase)
           || codec.Contains("aac", StringComparison.OrdinalIgnoreCase)
           || codec.Contains("mp4", StringComparison.OrdinalIgnoreCase);

    private static bool IsLossy(string extension, string codec)
        => string.Equals(extension, ".mp3", StringComparison.OrdinalIgnoreCase)
           || string.Equals(extension, ".aac", StringComparison.OrdinalIgnoreCase)
           || codec.Contains("mp3", StringComparison.OrdinalIgnoreCase)
           || codec.Contains("mpeg audio", StringComparison.OrdinalIgnoreCase)
           || (codec.Contains("aac", StringComparison.OrdinalIgnoreCase)
               && !codec.Contains("alac", StringComparison.OrdinalIgnoreCase));

    private static string FormatSampleRate(int sampleRate)
    {
        if (sampleRate % 1000 == 0)
        {
            return $"{sampleRate / 1000}kHz";
        }

        var khz = sampleRate / 1000.0;
        return $"{khz:0.#}kHz";
    }

    private static string ResolveCodecText(Properties properties)
    {
        try
        {
            return properties.Codecs == null
                ? string.Empty
                : string.Join(' ', properties.Codecs.Select(codec => codec.Description ?? string.Empty));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return string.Empty;
        }
    }
}

internal sealed record ActualAudioQuality(
    string Label,
    int BitsPerSample,
    int SampleRate,
    int BitrateKbps,
    bool IsLossless);
