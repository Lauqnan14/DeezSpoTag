using System.Diagnostics;

namespace DeezSpoTag.Web.Services;

/// <summary>Shared ffmpeg process creation for diagnostic audio reads.</summary>
internal static class FfmpegProcessFactory
{
    public static ProcessStartInfo CreateReadProcess(string executablePath)
        => new()
        {
            FileName = executablePath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
}
