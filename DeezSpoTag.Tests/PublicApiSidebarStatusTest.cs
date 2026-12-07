using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Integrations.Deezer;
using DeezSpoTag.Services.Download.Deezer;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Web.Controllers.Api;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Sidebar ring design (maintained): orange ("offline") whenever an enabled
/// provider's session requires verification or it is cooling down, even if the
/// health endpoint answers — the ring is the "can downloads actually use this
/// API" signal, for Deezer exactly as for the other platforms.
/// </summary>
public sealed class PublicApiSidebarStatusTest
{
    [Theory]
    [InlineData(1, true, false, true, false, "online")]
    [InlineData(1, false, true, false, false, "offline")] // verification required
    [InlineData(1, false, true, true, true, "offline")] // cooling down
    [InlineData(1, false, true, true, false, "offline")] // health checked, not online
    [InlineData(1, false, false, true, false, "unknown")] // never checked
    [InlineData(0, false, false, false, false, "unknown")] // nothing enabled
    public void ResolvePublicApiStatus_ReflectsVerificationAndCooldown(
        int enabledCount, bool online, bool allChecked, bool sessionValid, bool anyCoolingDown, string expected)
    {
        var result = Invoke(enabledCount, online, allChecked, sessionValid, anyCoolingDown);
        Assert.Equal(expected, result);
    }

    [Theory]
    // The Deezer ring follows the other platforms exactly: it is driven by the
    // public (Zarz) session alone. A valid ARL login must not turn it green
    // while the public session still requires verification.
    [InlineData(false, "offline", false)]
    [InlineData(true, "online", true)]
    public async Task DeezerSummary_RingReflectsPublicSessionVerification(bool zarzSessionValid, string expectedStatus, bool expectedOnline)
    {
        var controller = (PlatformAuthApiController)RuntimeHelpers.GetUninitializedObject(
            typeof(PlatformAuthApiController));
        SetField(controller, "_deezerPublicProviderRegistry", new StubDeezerProviderRegistry());
        SetField(controller, "_deezerPublicDownloads", new StubDeezerPublicDownloads(zarzSessionValid));

        var summary = await InvokeDeezerSummaryAsync(controller);

        Assert.Equal(expectedStatus, summary.GetType().GetProperty("Status")!.GetValue(summary));
        Assert.Equal(expectedOnline, summary.GetType().GetProperty("Online")!.GetValue(summary));
        Assert.Equal(zarzSessionValid, summary.GetType().GetProperty("SessionValid")!.GetValue(summary));
    }

    private static async Task<object> InvokeDeezerSummaryAsync(PlatformAuthApiController controller)
    {
        var method = typeof(PlatformAuthApiController).GetMethod(
            "GetPublicDeezerProvidersAsync",
            BindingFlags.NonPublic | BindingFlags.Instance,
            binder: null,
            types: [typeof(CancellationToken), typeof(bool)],
            modifiers: null);
        Assert.NotNull(method);
        var task = (Task)method!.Invoke(controller, [CancellationToken.None, false])!;
        await task;
        return task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    private static void SetField(object target, string name, object? value)
        => target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(target, value);

    private sealed class StubDeezerProviderRegistry : IDeezerPublicProviderRegistry
    {
        public Task<IReadOnlyList<DeezerPublicProvider>> GetProvidersAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<DeezerPublicProvider>>(
            [
                new DeezerPublicProvider(
                    "zarz-api", "zarz", "zarz-v2", "https://api.zarz.moe/v2/dl/dzr",
                    "https://api.zarz.moe/v1/health", "deezer",
                    Enabled: true, Status: "online",
                    LastCheckedAt: DateTimeOffset.UtcNow.AddMinutes(-1),
                    LastSuccessAt: DateTimeOffset.UtcNow.AddMinutes(-1),
                    FailureCategory: null, FailureMessage: null,
                    ResponseTimeMs: 42, CooldownUntil: null,
                    RequiresVerification: true)
            ]);

        public Task<IReadOnlyList<DeezerPublicProvider>> CheckEnabledProvidersAsync(CancellationToken cancellationToken)
            => GetProvidersAsync(cancellationToken);

        public Task<DeezerPublicProvider?> SetEnabledAsync(string providerId, bool enabled, CancellationToken cancellationToken)
            => Task.FromResult<DeezerPublicProvider?>(null);

        public Task RecordSuccessAsync(string providerId, long responseTimeMs, CancellationToken cancellationToken)
            => Task.CompletedTask;

        public Task RecordFailureAsync(string providerId, string category, long responseTimeMs, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    private sealed class StubDeezerPublicDownloads(bool sessionValid) : IDeezerPublicDownloadService
    {
        public Task<ZarzSessionStatus> GetPublicDownloadSessionStatusAsync(CancellationToken cancellationToken)
            => Task.FromResult(new ZarzSessionStatus(sessionValid, sessionValid ? "valid" : "missing", null, DateTimeOffset.UtcNow));
        public Task<bool> HasPublicDownloadSessionAsync(CancellationToken cancellationToken) => Task.FromResult(sessionValid);
        public Task<bool> PeekPublicDownloadSessionAsync(CancellationToken cancellationToken) => Task.FromResult(sessionValid);
        public Task<string?> BeginPublicDownloadVerificationAsync(CancellationToken cancellationToken, string? publicAppBaseUrl = null)
            => Task.FromResult<string?>(null);
        public Task CompletePublicDownloadVerificationAsync(string grant, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<bool> IsEligibleAsync(CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<DeezerPublicDownloadDescriptor> ResolveDownloadAsync(string trackId, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<(string Path, DeezerPublicDownloadDescriptor Descriptor)> AcquireToFileAsync(string trackId, string outputPath, CancellationToken cancellationToken)
            => throw new NotSupportedException();
        public Task<string> AcquireToFileAsync(DeezerPublicDownloadDescriptor descriptor, string outputPath, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }

    private static string Invoke(int enabledCount, bool online, bool allChecked, bool sessionValid, bool anyCoolingDown)
    {
        var method = typeof(PlatformAuthApiController).GetMethod(
            "ResolvePublicApiStatus",
            BindingFlags.NonPublic | BindingFlags.Static,
            binder: null,
            types: [typeof(int), typeof(bool), typeof(bool), typeof(bool), typeof(bool)],
            modifiers: null);
        Assert.NotNull(method);
        return (string)method!.Invoke(null, [enabledCount, online, allChecked, sessionValid, anyCoolingDown])!;
    }
}
