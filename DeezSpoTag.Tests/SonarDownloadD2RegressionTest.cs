using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Download.Tidal;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class SonarDownloadD2RegressionTest
{
    [Fact]
    public async Task TidalRetainedConversion_CancellationInterruptsPipeDrainAfterConverterExits()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), $"tidal-d2-cancellation-{Guid.NewGuid():N}");
        var converterPath = Path.Combine(root, "ffmpeg");
        var sourcePath = Path.Combine(root, "retained.m4a.tmp");
        var outputPath = Path.Combine(root, "retained.flac");
        var parentPidPath = Path.Combine(root, "parent.pid");
        var childPidPath = Path.Combine(root, "child.pid");
        var previousConverter = Environment.GetEnvironmentVariable("DEEZSPOTAG_FFMPEG_PATH");
        int? childPid = null;
        try
        {
            Directory.CreateDirectory(root);
            await File.WriteAllTextAsync(converterPath, """
                #!/bin/sh
                if [ "$1" = "-version" ]; then
                    exit 0
                fi
                sleep 30 &
                echo $! > "$(dirname "$0")/child.pid"
                echo $$ > "$(dirname "$0")/parent.pid"
                exit 0
                """);
            File.SetUnixFileMode(
                converterPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            await File.WriteAllBytesAsync(sourcePath, [1, 2, 3, 4]);
            Environment.SetEnvironmentVariable("DEEZSPOTAG_FFMPEG_PATH", converterPath);

            var method = typeof(TidalDownloadService).GetMethod(
                "ConvertTempToFlacAsync",
                BindingFlags.NonPublic | BindingFlags.Static);
            Assert.NotNull(method);
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var conversion = Assert.IsAssignableFrom<Task>(method.Invoke(
                null,
                [sourcePath, outputPath, cancellation.Token]));

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!File.Exists(parentPidPath) || !File.Exists(childPidPath))
            {
                Assert.True(DateTime.UtcNow < deadline, "The fake ffmpeg process did not start.");
                await Task.Delay(20);
            }

            childPid = int.Parse(await File.ReadAllTextAsync(childPidPath));
            var parentPid = int.Parse(await File.ReadAllTextAsync(parentPidPath));
            await WaitForProcessExitAsync(parentPid, deadline);
            // Let WaitForExitAsync complete so cancellation must interrupt the outstanding pipe reads.
            await Task.Delay(100);
            cancellation.Cancel();

            var completed = await Task.WhenAny(conversion, Task.Delay(TimeSpan.FromSeconds(5)));
            Assert.Same(conversion, completed);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => conversion);
            Assert.True(File.Exists(sourcePath));
            Assert.False(File.Exists(outputPath + ".converting.flac"));
        }
        finally
        {
            if (childPid.HasValue)
            {
                TryStopProcess(childPid.Value);
            }
            Environment.SetEnvironmentVariable("DEEZSPOTAG_FFMPEG_PATH", previousConverter);
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private static async Task WaitForProcessExitAsync(int processId, DateTime deadline)
    {
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var process = Process.GetProcessById(processId);
                if (process.HasExited)
                {
                    return;
                }
            }
            catch (ArgumentException)
            {
                return;
            }
            catch (InvalidOperationException)
            {
                return;
            }

            await Task.Delay(20);
        }

        throw new TimeoutException("The fake ffmpeg process did not exit.");
    }

    private static void TryStopProcess(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // The process already exited.
        }
        catch (ArgumentException)
        {
            // The process was already reaped.
        }
    }
}
