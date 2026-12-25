using System.Runtime.InteropServices;

namespace DeezSpoTag.Web.Services;

internal static class FfmpegPathResolver
{
    public static string? ResolveExecutable()
    {
        var configuredPath = Environment.GetEnvironmentVariable("DEEZSPOTAG_FFMPEG_PATH");
        if (IsUsableExecutable(configuredPath))
        {
            return Path.GetFullPath(configuredPath!);
        }

        return GetCandidates().FirstOrDefault(IsUsableExecutable);
    }

    /// <summary>
    /// Resolves ffprobe by reusing the existing FFmpeg configuration: an explicit
    /// DEEZSPOTAG_FFPROBE_PATH / FFPROBE_PATH override wins, then the probe shipped
    /// next to the resolved ffmpeg, then the standard install locations.
    /// </summary>
    public static string? ResolveFfprobeExecutable()
    {
        var configuredPath = FirstNonEmpty(
            Environment.GetEnvironmentVariable("DEEZSPOTAG_FFPROBE_PATH"),
            Environment.GetEnvironmentVariable("FFPROBE_PATH"));
        if (IsUsableExecutable(configuredPath))
        {
            return Path.GetFullPath(configuredPath!);
        }

        var ffmpeg = ResolveExecutable();
        if (!string.IsNullOrWhiteSpace(ffmpeg))
        {
            var sibling = Path.Join(
                Path.GetDirectoryName(ffmpeg),
                RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "ffprobe.exe" : "ffprobe");
            if (IsUsableExecutable(sibling))
            {
                return Path.GetFullPath(sibling);
            }
        }

        return GetFfprobeCandidates().FirstOrDefault(IsUsableExecutable);
    }

    private static string? FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

    private static IEnumerable<string> GetCandidates()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            return
            [
                Path.Join(programFiles, "ffmpeg", "bin", "ffmpeg.exe"),
                Path.Join(programFilesX86, "ffmpeg", "bin", "ffmpeg.exe"),
                @"C:\ffmpeg\bin\ffmpeg.exe"
            ];
        }

        return
        [
            "/usr/bin/ffmpeg",
            "/usr/local/bin/ffmpeg",
            "/bin/ffmpeg"
        ];
    }

    private static IEnumerable<string> GetFfprobeCandidates()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            return
            [
                Path.Join(programFiles, "ffmpeg", "bin", "ffprobe.exe"),
                Path.Join(programFilesX86, "ffmpeg", "bin", "ffprobe.exe"),
                @"C:\ffmpeg\bin\ffprobe.exe"
            ];
        }

        return
        [
            "/usr/bin/ffprobe",
            "/usr/local/bin/ffprobe",
            "/bin/ffprobe"
        ];
    }

    private static bool IsUsableExecutable(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            return File.Exists(path);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }
}
