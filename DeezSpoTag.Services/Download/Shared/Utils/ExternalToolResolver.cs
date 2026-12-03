using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;

namespace DeezSpoTag.Services.Download.Shared.Utils;

public static class ExternalToolResolver
{
    private const int VersionProbeTimeoutMs = 3000;
    private const int MaxDiagnosticChars = 2048;

    public enum ToolProbeFailureCode
    {
        NotFound = 0,
        PermissionDenied = 1,
        StartFailed = 2,
        TimedOut = 3,
        NonZeroExit = 4
    }

    /// <summary>One bounded, typed outcome of a version probe.</summary>
    public sealed record ToolProbeResult(string? Path, ToolProbeFailureCode? FailureCode, string Diagnostic)
    {
        public bool IsSuccess => Path is not null && FailureCode is null;

        public static ToolProbeResult Success(string path) => new(path, null, string.Empty);

        public static ToolProbeResult Failure(ToolProbeFailureCode code, string diagnostic)
            => new(null, code, Truncate(diagnostic));

        private static string Truncate(string? text)
        {
            var oneLine = (text ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ');
            return oneLine.Length <= MaxDiagnosticChars ? oneLine : oneLine[..MaxDiagnosticChars];
        }
    }

    /// <summary>Preserves every candidate's distinct outcome instead of collapsing them to "absent".</summary>
    public sealed record ToolResolutionResult(string? Path, IReadOnlyList<ToolProbeResult> Attempts)
    {
        public bool IsSuccess => Path is not null;

        public ToolProbeResult? PrimaryFailure => Attempts.FirstOrDefault(attempt => !attempt.IsSuccess);

        public static ToolResolutionResult Success(string path, IReadOnlyList<ToolProbeResult> attempts)
            => new(path, attempts);

        public static ToolResolutionResult Failure(IReadOnlyList<ToolProbeResult> attempts)
            => new(null, attempts);
    }

    public static string? ResolveFfmpegPath() => ResolveExecutablePath("ffmpeg");

    public static string? ResolveFfprobePath() => ResolveExecutablePath("ffprobe");

    public static ToolResolutionResult ResolveFfmpegTool() => ResolveExecutableResult("ffmpeg");

    public static string? ResolveExecutablePath(string executableName)
        => ResolveExecutableResult(executableName).Path;

    public static ToolResolutionResult ResolveExecutableResult(string executableName)
    {
        var attempts = new List<ToolProbeResult>();
        if (string.IsNullOrWhiteSpace(executableName))
        {
            return ToolResolutionResult.Failure(attempts);
        }

        // Preserve the original override precedence: the secondary variable is consulted only
        // when the primary is absent. A failing primary override does not fall through to it.
        var envName = executableName.ToUpperInvariant();
        var configuredPath = Environment.GetEnvironmentVariable($"DEEZSPOTAG_{envName}_PATH");
        if (string.IsNullOrWhiteSpace(configuredPath))
        {
            configuredPath = Environment.GetEnvironmentVariable($"{envName}_PATH");
        }

        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            var probed = ProbeVersion(configuredPath);
            attempts.Add(probed);
            if (probed.IsSuccess)
            {
                return ToolResolutionResult.Success(probed.Path!, attempts);
            }
        }

        var candidates = OperatingSystem.IsWindows()
            ? new[] { $"{executableName}.exe", executableName }
            : new[] { $"/usr/bin/{executableName}", $"/usr/local/bin/{executableName}", $"/bin/{executableName}", executableName };

        foreach (var candidate in candidates)
        {
            var probed = ProbeVersion(candidate);
            attempts.Add(probed);
            if (probed.IsSuccess)
            {
                return ToolResolutionResult.Success(probed.Path!, attempts);
            }
        }

        return ToolResolutionResult.Failure(attempts);
    }

    /// <summary>
    /// Runs the existing bounded <c>-version</c> probe and reports why it failed. Both pipes are
    /// drained while waiting; a timed-out child is killed and reaped before the result is returned.
    /// </summary>
    public static ToolProbeResult ProbeVersion(string executable)
    {
        if (string.IsNullOrWhiteSpace(executable))
        {
            return ToolProbeResult.Failure(ToolProbeFailureCode.NotFound, "No executable path was supplied.");
        }

        // Resolve bare commands before the session wrapper launches them, preserving PATH
        // order and distinguishing an absent command from a permission-denied candidate.
        var looksLikePath = Path.IsPathRooted(executable)
            || executable.Contains(Path.DirectorySeparatorChar)
            || executable.Contains(Path.AltDirectorySeparatorChar);
        if (looksLikePath && !File.Exists(executable))
        {
            return ToolProbeResult.Failure(ToolProbeFailureCode.NotFound, $"Executable not found: {executable}");
        }
        // A wrapper process would otherwise report its own exec failure (typically exit 127)
        // as a tool exit. Resolve bare commands the same way Process.Start does, before launch.
        if (!looksLikePath && OperatingSystem.IsLinux())
        {
            var resolved = ResolveCommandOnPath(executable);
            if (!resolved.IsSuccess) return resolved;
            executable = resolved.Path!;
            looksLikePath = true;
        }
        if (OperatingSystem.IsLinux() && looksLikePath && File.Exists(executable))
        {
            var mode = File.GetUnixFileMode(executable);
            if ((mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0)
            {
                return ToolProbeResult.Failure(ToolProbeFailureCode.PermissionDenied,
                    $"Executable is not runnable: {executable}");
            }
        }

        // On Linux, launch in a private session so a descendant that inherits a redirected
        // pipe can be terminated as a group even after the probed process has exited.
        var usePrivateSession = OperatingSystem.IsLinux() && File.Exists("/usr/bin/setsid");
        try
        {
            var startInfo = new ProcessStartInfo
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            if (usePrivateSession)
            {
                startInfo.FileName = "/usr/bin/setsid";
                startInfo.ArgumentList.Add(executable);
                startInfo.ArgumentList.Add("-version");
            }
            else
            {
                startInfo.FileName = executable;
                startInfo.ArgumentList.Add("-version");
            }
            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return ToolProbeResult.Failure(ToolProbeFailureCode.StartFailed, "The version probe process did not start.");
            }

            var stdout = new StringBuilder();
            var stderr = new StringBuilder();
            using var drainComplete = new ManualResetEventSlim(initialState: false);
            var endOfStreams = 0;
            void Track(bool isEnd)
            {
                if (isEnd && Interlocked.Increment(ref endOfStreams) == 2) drainComplete.Set();
            }
            process.OutputDataReceived += (_, args) =>
            {
                Track(args.Data is null);
                AppendBounded(stdout, args.Data);
            };
            process.ErrorDataReceived += (_, args) =>
            {
                Track(args.Data is null);
                AppendBounded(stderr, args.Data);
            };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            var elapsed = Stopwatch.StartNew();
            bool exited;
            try { exited = process.WaitForExit(VersionProbeTimeoutMs); }
            catch (Exception ex) when (ex is not OperationCanceledException) { exited = false; }
            if (!exited)
            {
                KillAndReapBounded(process, usePrivateSession ? process.Id : null);
                return ToolProbeResult.Failure(ToolProbeFailureCode.TimedOut,
                    $"Version probe timed out after {VersionProbeTimeoutMs} ms.");
            }

            // WaitForExit(int) does not wait for async pipe handlers. Bound the drain itself so
            // an orphaned grandchild holding a redirected pipe cannot extend the probe deadline.
            var remaining = Math.Max(1, VersionProbeTimeoutMs - (int)Math.Min(int.MaxValue, elapsed.ElapsedMilliseconds));
            if (!drainComplete.Wait(remaining))
            {
                KillAndReapBounded(process, usePrivateSession ? process.Id : null);
                return ToolProbeResult.Failure(ToolProbeFailureCode.TimedOut,
                    $"Version probe pipe drain timed out after {VersionProbeTimeoutMs} ms.");
            }

            if (process.ExitCode != 0)
            {
                return ToolProbeResult.Failure(ToolProbeFailureCode.NonZeroExit,
                    $"Version probe exited with code {process.ExitCode}: {stderr}");
            }
            return ToolProbeResult.Success(executable);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 2)
        {
            return ToolProbeResult.Failure(ToolProbeFailureCode.NotFound, ex.Message);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode is 5 or 13)
        {
            return ToolProbeResult.Failure(ToolProbeFailureCode.PermissionDenied, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ToolProbeResult.Failure(ToolProbeFailureCode.StartFailed, ex.Message);
        }
    }

    public static bool TryExecuteVersion(string executable) => ProbeVersion(executable).IsSuccess;

    [SupportedOSPlatform("linux")]
    private static ToolProbeResult ResolveCommandOnPath(string command)
    {
        var permissionDenied = false;
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var directory in path.Split(Path.PathSeparator))
        {
            // An empty PATH entry denotes the current directory, just as execvp does.
            var candidate = Path.GetFullPath(Path.Combine(directory, command));
            if (!File.Exists(candidate)) continue;
            var mode = File.GetUnixFileMode(candidate);
            if ((mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0)
            {
                return ToolProbeResult.Success(candidate);
            }
            permissionDenied = true;
        }
        return permissionDenied
            ? ToolProbeResult.Failure(ToolProbeFailureCode.PermissionDenied, $"Executable on PATH is not runnable: {command}")
            : ToolProbeResult.Failure(ToolProbeFailureCode.NotFound, $"Executable not found on PATH: {command}");
    }

    private static void KillAndReapBounded(Process process, int? privateSessionId)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { /* Already exited. */ }

        // The tree kill cannot reach descendants once the direct child has exited. With a
        // private session, the session id is the child's pid, so signal the whole group.
        if (privateSessionId is > 1 && OperatingSystem.IsLinux())
        {
            try
            {
                using var kill = Process.Start(new ProcessStartInfo("/bin/kill")
                {
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    ArgumentList = { "-KILL", "--", $"-{privateSessionId}" }
                });
                kill?.WaitForExit(Math.Max(1, VersionProbeTimeoutMs));
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { /* Group already gone. */ }
        }

        try
        {
            process.WaitForExit(Math.Max(1, VersionProbeTimeoutMs));
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { /* Best-effort reap. */ }
    }

    private static void AppendBounded(StringBuilder buffer, string? line)
    {
        if (string.IsNullOrEmpty(line) || buffer.Length >= MaxDiagnosticChars) return;
        lock (buffer)
        {
            var remaining = MaxDiagnosticChars - buffer.Length;
            buffer.Append(line.Length <= remaining ? line : line[..remaining]);
        }
    }
}
