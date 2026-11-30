using System;
using System.IO;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
///     Every engine processor routes cancellation through the shared
///     <c>EngineAudioPostDownloadHelper</c> decisions, which check a user pause before a user
///     cancel; otherwise the cancelled branch runs and the item flips to "cancelled".
/// </summary>
public sealed class QobuzPauseGuardrailTest
{
    [Fact]
    public void EngineProcessors_RouteCancellationThroughSharedHelper()
    {
        foreach (var relativePath in new[]
                 {
                     "../../../../DeezSpoTag.Services/Download/Deezer/DeezerEngineProcessor.cs",
                     "../../../../DeezSpoTag.Services/Download/Apple/AppleEngineProcessor.cs",
                     "../../../../DeezSpoTag.Services/Download/Qobuz/QobuzEngineProcessor.cs"
                 })
        {
            var source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, relativePath));
            Assert.Contains(
                "EngineAudioPostDownloadHelper.HandleCancellationAsync",
                source,
                StringComparison.Ordinal);
        }
    }

    [Fact]
    public void SharedHelper_ChecksUserPauseBeforeUserCancel()
    {
        var shared = File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory,
            "../../../../DeezSpoTag.Services/Download/Shared/EngineAudioPostDownloadHelper.cs"));

        // The decision method must own the terminal-state guard, the pause check and the
        // cancel check, in that order.
        var decisionIndex = shared.IndexOf("GetCancellationDecisionAsync", StringComparison.Ordinal);
        Assert.True(decisionIndex >= 0, "EngineAudioPostDownloadHelper must own the cancellation decision.");
        var pauseIndex = shared.IndexOf("WasUserPaused", decisionIndex, StringComparison.Ordinal);
        var cancelIndex = shared.IndexOf("WasUserCanceled", decisionIndex, StringComparison.Ordinal);
        Assert.True(pauseIndex >= 0, "The shared decision must check for a user pause.");
        Assert.True(cancelIndex > pauseIndex, "The user-pause check must run before the user-cancel check.");
        Assert.Contains("PausedStatus", shared, StringComparison.Ordinal);
    }
}
