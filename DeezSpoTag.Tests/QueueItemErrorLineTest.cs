using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Soulseek;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
///     The item's error is one line under its title in the queue list.
/// </summary>
/// <remarks>
///     <para>
///         It is read at a glance, in a column that has to fit, by someone deciding whether to retry. A
///         paragraph there is worse than no message: it pushes the title out of view, and the sentences a person
///         does not need - a remote path, a peer name, a transport's error text - are the ones that bury the
///         sentence they do.
///     </para>
///     <para>
///         The diagnosis is not lost by shortening it. It is written to the log and kept on the item's fallback
///         history, so this test also holds the log line in place.
///     </para>
/// </remarks>
public sealed class QueueItemErrorLineTest
{
    /// <summary>
    ///     The longest a line may be. The CSS gives the error its own line under the title, so a message longer
    ///     than this wraps and becomes the paragraph this test exists to prevent.
    /// </summary>
    private const int MaxLineLength = 60;

    [Fact]
    public void AcquisitionExhaustionSummary_PreservesKnownBudgetAndHttpStatusWithoutRawProviderText()
    {
        var payload = new SoulseekQueueItem
        {
            FallbackPlan = [new("step-0", "tidal", "LOSSLESS", [], "direct_url"), new("step-1", "deezer", "9", [], "direct_url")],
            FallbackHistory =
            [
                new("step-0", "failed", FallbackFailureClassifier.ProviderTimeout, "Stream resolution budget exhausted.",
                    FailureStage: FallbackFailureClassifier.AcquisitionStage),
                new("step-1", "failed", FallbackFailureClassifier.ProviderTransient, "HTTP 503: PROVIDER_UNAVAILABLE",
                    FailureStage: FallbackFailureClassifier.AcquisitionStage, HttpStatusCode: 503)
            ]
        };
        var method = typeof(EngineFallbackCoordinator).GetMethod("BuildExhaustionMessage", BindingFlags.NonPublic | BindingFlags.Static)!;
        var line = (string)method.Invoke(null, [payload, "tidal"])!;
        Assert.Contains("stream resolution budget exhausted", line);
        Assert.Contains("HTTP 503", line);
    }

    public static IEnumerable<object[]> EveryFailureClass()
    {
        // The whole vocabulary, not the classes seen in one failure: a message that is short for the common
        // case and a paragraph for the rare one is a message that is a paragraph. The classifier is internal, so
        // the vocabulary is read from the file that defines it - which also fails the test if a class is added
        // there without a clause here, which is the point.
        var classes = Source("DeezSpoTag.Services/Download/Fallback/FallbackFailureClassifier.cs")
            .Split('\n')
            .Select(line => System.Text.RegularExpressions.Regex.Match(
                line.Trim(),
                "^public const string (?<name>[A-Za-z]+) = \"(?<value>[^\"]+)\";$"))
            .Where(match => match.Success)
            .Select(match => match.Groups["value"].Value)
            .ToArray();

        Assert.NotEmpty(classes);

        return classes
            .Select(constant => new object[] { constant })
            .Concat([new object[] { string.Empty }])
            .Concat([new object[] { "some_class_nobody_has_seen" }]);
    }

    [Theory]
    [MemberData(nameof(EveryFailureClass))]
    public void TheExhaustionLineIsOneShortSentenceForEveryFailureClass(string errorClass)
    {
        var line = Line(errorClass);

        Assert.False(line.Contains('\n'), $"The item's error must be one line, got: {line}");
        Assert.True(
            line.Length <= MaxLineLength,
            $"The item's error must fit one line of at most {MaxLineLength} characters, got {line.Length}: {line}");
        Assert.Equal('.', line[^1]);
        Assert.DoesNotContain(". ", line, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(EveryFailureClass))]
    public void TheExhaustionLineNamesTheSourceAndNothingInternal(string errorClass)
    {
        var line = Line(errorClass);

        Assert.StartsWith("Soulseek ", line, StringComparison.Ordinal);
        Assert.DoesNotContain("slskd", line, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("http", line, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\\\\", line, StringComparison.Ordinal);
    }

    [Fact]
    public void ExhaustedFallback_ShowsEachAttemptedEngineAndQuality()
    {
        var payload = new SoulseekQueueItem
        {
            FallbackPlan = [new("step-0", "qobuz", "6", [], "isrc"), new("step-1", "amazon", "HD_FLAC", [], "isrc")],
            FallbackHistory = [new("step-0", "failed", "provider_verification_required", "403"), new("step-1", "skipped", "unresolved", "missing URL")]
        };
        var method = typeof(EngineFallbackCoordinator).GetMethod("BuildExhaustionMessage", BindingFlags.NonPublic | BindingFlags.Static)!;
        var line = (string)method.Invoke(null, new object[] { payload, "tidal" })!;
        // "unresolved" is a failed peer search, not a confirmed catalogue absence; it must
        // not be described as the provider having no copy of the track.
        Assert.Equal("Qobuz (6) download API session needs verification; Amazon Music (HD_FLAC) could not confirm a download source.", line);
    }

    [Fact]
    public void ExhaustedFallback_UsesSavedSelectionAndLatestOutcomeForEachQuality()
    {
        var settings = new DeezSpoTagSettings { Service = "custom" };
        settings.DownloadEngineOrder.Enabled = true;
        settings.DownloadEngineOrder.Engines.Single(engine => engine.Engine == "amazon")
            .Qualities.Single(quality => quality.Quality == "OPUS").Enabled = false;
        settings.DownloadEngineOrder.Engines.Single(engine => engine.Engine == "apple").Enabled = false;
        var payload = new SoulseekQueueItem
        {
            SourceSettingsSnapshot = QueueSourceSettingsSnapshot.Capture(settings),
            FallbackPlan =
            [
                new("step-0", "tidal", "HI_RES", [], "isrc"),
                new("step-1", "tidal", "LOSSLESS", [], "isrc"),
                new("step-2", "qobuz", "6", [], "isrc"),
                new("step-3", "amazon", "OPUS", [], "isrc"),
                new("step-4", "apple", "ALAC", [], "isrc")
            ],
            FallbackHistory =
            [
                new("step-0", "failed", "provider_verification_required", "old failure"),
                new("step-0", "failed", "provider_rate_limited", "latest failure"),
                new("step-1", "failed", "provider_rate_limited", "429"),
                new("step-2", "skipped", "quality_below_requested", "wrong quality"),
                new("step-3", "failed", "provider_verification_required", "disabled quality"),
                new("step-4", "failed", "provider_verification_required", "disabled engine")
            ]
        };
        var method = typeof(EngineFallbackCoordinator).GetMethod("BuildExhaustionMessage", BindingFlags.NonPublic | BindingFlags.Static)!;
        var line = (string)method.Invoke(null, [payload, "amazon"])!;

        Assert.Equal("Tidal (HI_RES, LOSSLESS) rate-limited the request; Qobuz (6) cannot offer that quality.", line);
        Assert.DoesNotContain("OPUS", line);
        Assert.DoesNotContain("Apple", line);
        Assert.DoesNotContain("verification", line);
    }


    /// <summary>
    /// The exhaustion summary describes the walk that just ran: the latest current-
    /// generation attempt per step. A finished generation's terminal answer is diagnostic
    /// history and must never resurface as this attempt's failure reason.
    /// </summary>
    [Fact]
    public void ExhaustionSummary_ShowsTheCurrentGenerationsReasonNotTheStaleOne()
    {
        var payload = new SoulseekQueueItem
        {
            RetryGeneration = 1,
            FallbackPlan =
            [
                new("step-0", "qobuz", "7", [], "isrc"),
                new("step-1", "tidal", "LOSSLESS", [], "isrc")
            ],
            FallbackHistory =
            [
                new("step-0", "failed", "unavailable", "stale generation reason", 0),
                new("step-1", "failed", "unavailable", "stale generation reason", 0),
                new("step-0", "skipped", "provider_timeout", "current generation reason", 1),
                new("step-1", "skipped", "provider_timeout", "current generation reason", 1)
            ]
        };
        var method = typeof(EngineFallbackCoordinator).GetMethod("BuildExhaustionMessage", BindingFlags.NonPublic | BindingFlags.Static)!;
        var line = (string)method.Invoke(null, new object[] { payload, "qobuz" })!;

        // The current generation's timeouts are the reasons shown; the stale generation's
        // conclusive-unavailable phrasing must not resurface for either step.
        Assert.Contains("timed out", line, StringComparison.Ordinal);
        Assert.DoesNotContain("had no copy of this track", line, StringComparison.Ordinal);
    }


    /// <summary>
    /// Mixed conclusive outcomes across generations decide from the current generation
    /// only: an old generation that conclusively answered every step, plus a current
    /// generation that has answered only some, must not read as conclusively unavailable.
    /// </summary>
    [Fact]
    public void ExhaustionSummary_MixedGenerations_DecideFromTheCurrentOne()
    {
        var payload = new SoulseekQueueItem
        {
            RetryGeneration = 1,
            FallbackPlan =
            [
                new("step-0", "qobuz", "7", [], "isrc"),
                new("step-1", "tidal", "LOSSLESS", [], "isrc")
            ],
            FallbackHistory =
            [
                new("step-0", "failed", "unavailable", "old generation answered conclusively", 0),
                new("step-1", "failed", "unavailable", "old generation answered conclusively", 0),
                new("step-0", "skipped", "unavailable", "current generation answered this step", 1)
            ]
        };
        var method = typeof(EngineFallbackCoordinator).GetMethod("BuildExhaustionMessage", BindingFlags.NonPublic | BindingFlags.Static)!;
        var line = (string)method.Invoke(null, new object[] { payload, "qobuz" })!;

        // The current generation's own step answer is shown; the stale generation's
        // conclusive answer for the still-unanswered tidal step never resurfaces.
        Assert.Contains("Qobuz", line, StringComparison.Ordinal);
        Assert.Contains("had no copy of this track", line, StringComparison.Ordinal);
        Assert.DoesNotContain("Tidal", line, StringComparison.Ordinal);

        // The unavailable verdict for the item as a whole is judged from the current
        // generation: the tidal step has not answered, so the plan is not unavailable.
        Assert.False(FallbackFailureClassifier.IsPlanUnavailable(
            payload.FallbackPlan, payload.FallbackHistory, payload.SourceSettingsSnapshot, payload.RetryGeneration));
        Assert.True(FallbackFailureClassifier.IsPlanUnavailable(
            payload.FallbackPlan, payload.FallbackHistory, payload.SourceSettingsSnapshot, 0));
    }


    /// <summary>
    /// RED (Task 3): when the current generation is conclusively absent but an old
    /// generation answered quality-below for the same step, the wording must follow the
    /// current generation - plain absence - and never borrow the stale quality verdict.
    /// </summary>
    [Fact]
    public void ExhaustionWording_StaleQualityAnswerCannotRelabelCurrentAbsence()
    {
        var payload = new SoulseekQueueItem
        {
            SpotifyId = "7ybEwT5YLzprwTXO0LfLPm",
            RetryGeneration = 1,
            FallbackPlan =
            [
                new("step-0", "qobuz", "7", [], "isrc"),
                new("step-1", "tidal", "LOSSLESS", [], "isrc")
            ],
            FallbackHistory =
            [
                new("step-0", "skipped", "quality_below_requested", "old generation: below quality", 0),
                new("step-0", "skipped", "unavailable", "current generation: absent", 1),
                new("step-1", "skipped", "unavailable", "current generation: absent", 1)
            ]
        };
        var method = typeof(EngineFallbackCoordinator).GetMethod("BuildExhaustionMessage", BindingFlags.NonPublic | BindingFlags.Static)!;
        var line = (string)method.Invoke(null, new object[] { payload, "qobuz" })!;

        Assert.Contains("not on any enabled download source", line, StringComparison.Ordinal);
        Assert.DoesNotContain("at the selected quality", line, StringComparison.Ordinal);
    }

    /// <summary>
    /// The plan's own delayed-write case: an old generation's answer can be appended to the
    /// history AFTER the current generation's entries (a delayed response finishing late).
    /// Insertion order must never decide the verdict - only the generation field does.
    /// </summary>
    [Fact]
    public void ExhaustionWording_DelayedStaleWriteCannotRelabelTheCurrentVerdict()
    {
        var payload = new SoulseekQueueItem
        {
            SpotifyId = "7ybEwT5YLzprwTXO0LfLPm",
            RetryGeneration = 1,
            FallbackPlan =
            [
                new("step-0", "qobuz", "7", [], "isrc"),
                new("step-1", "tidal", "LOSSLESS", [], "isrc")
            ],
            FallbackHistory =
            [
                new("step-0", "skipped", "unavailable", "current generation: absent", 1),
                new("step-1", "skipped", "unavailable", "current generation: absent", 1),
                // A delayed old-generation response, persisted after the current walk's rows.
                new("step-0", "skipped", "quality_below_requested", "delayed stale write: below quality", 0)
            ]
        };
        var method = typeof(EngineFallbackCoordinator).GetMethod("BuildExhaustionMessage", BindingFlags.NonPublic | BindingFlags.Static)!;
        var line = (string)method.Invoke(null, new object[] { payload, "qobuz" })!;

        Assert.Contains("not on any enabled download source", line, StringComparison.Ordinal);
        Assert.DoesNotContain("at the selected quality", line, StringComparison.Ordinal);
    }

    /// <summary>
    /// The reverse mix - an old generation answered absence, the current generation answered
    /// quality-below - must keep the current quality wording.
    /// </summary>
    [Fact]
    public void ExhaustionWording_CurrentQualityAnswerIsNotSuppressedByStaleAbsence()
    {
        var payload = new SoulseekQueueItem
        {
            SpotifyId = "7ybEwT5YLzprwTXO0LfLPm",
            RetryGeneration = 1,
            FallbackPlan =
            [
                new("step-0", "qobuz", "7", [], "isrc"),
                new("step-1", "tidal", "LOSSLESS", [], "isrc")
            ],
            FallbackHistory =
            [
                new("step-0", "skipped", "unavailable", "old generation: absent", 0),
                new("step-0", "skipped", "quality_below_requested", "current generation: below quality", 1),
                new("step-1", "skipped", "quality_below_requested", "current generation: below quality", 1)
            ]
        };
        var method = typeof(EngineFallbackCoordinator).GetMethod("BuildExhaustionMessage", BindingFlags.NonPublic | BindingFlags.Static)!;
        var line = (string)method.Invoke(null, new object[] { payload, "qobuz" })!;

        Assert.Contains("at the selected quality", line, StringComparison.Ordinal);
        Assert.DoesNotContain("not on any enabled download source", line, StringComparison.Ordinal);
    }

    [Fact]
    public void AnEmptyHistoryStillGivesOneShortLine()
    {
        // The line is built when a walk ends, which is also when the history may not have been written. It still
        // has to be a line.
        var line = Exhaust("", "Soulseek");

        Assert.Equal("Soulseek did not deliver the file.", line);
    }

    [Fact]
    public void AllConclusivelyAbsentWithSpotifyIdentity_ClarityOverAFailureLine()
    {
        // When every enabled engine conclusively answered that the recording is absent, the
        // reader needs the cross-platform fact stated plainly: the identity is resolved on
        // Spotify and no enabled download source has it. The same conclusive-unavailability
        // rule that governs the item's status governs this sentence.
        var payload = new SoulseekQueueItem
        {
            SpotifyId = "7ybEwT5YLzprwTXO0LfLPm",
            FallbackPlan =
            [
                new("step-0", "qobuz", "7", [], "isrc"),
                new("step-1", "tidal", "LOSSLESS", [], "isrc"),
                new("step-2", "amazon", "HD_FLAC", [], "isrc")
            ],
            FallbackHistory =
            [
                new("step-0", "skipped", "unavailable", "qobuz quality=7: recording absent"),
                new("step-1", "skipped", "unavailable", "tidal quality=LOSSLESS: recording absent"),
                new("step-2", "skipped", "unavailable", "amazon: recording absent")
            ]
        };
        var method = typeof(EngineFallbackCoordinator).GetMethod("BuildExhaustionMessage", BindingFlags.NonPublic | BindingFlags.Static)!;
        var line = (string)method.Invoke(null, new object[] { payload, "qobuz" })!;

        Assert.Contains("not on any enabled download source", line, StringComparison.Ordinal);
        Assert.Contains("Spotify only", line, StringComparison.Ordinal);
    }

    /// <summary>
    /// A conclusive below-quality answer is an availability statement about the selected
    /// quality, not absence: the recording may exist on those sources at a lower quality.
    /// The clarification must never word that as "not on any enabled download source".
    /// </summary>
    [Fact]
    public void ConclusiveBelowQualityWithSpotifyIdentity_StatesTheQualityLimitNotAbsence()
    {
        var payload = new SoulseekQueueItem
        {
            SpotifyId = "7ybEwT5YLzprwTXO0LfLPm",
            FallbackPlan =
            [
                new("step-0", "qobuz", "7", [], "isrc"),
                new("step-1", "tidal", "LOSSLESS", [], "isrc")
            ],
            FallbackHistory =
            [
                new("step-0", "skipped", "quality_below_requested", "qobuz quality=7: below request"),
                new("step-1", "skipped", "catalog_quality_below_requested", "tidal quality=LOSSLESS: catalogue below request")
            ]
        };
        var method = typeof(EngineFallbackCoordinator).GetMethod("BuildExhaustionMessage", BindingFlags.NonPublic | BindingFlags.Static)!;
        var line = (string)method.Invoke(null, new object[] { payload, "qobuz" })!;

        Assert.Contains("at the selected quality", line, StringComparison.Ordinal);
        Assert.DoesNotContain("not on any enabled download source", line, StringComparison.Ordinal);
        Assert.DoesNotContain("Spotify only", line, StringComparison.Ordinal);
    }

    [Fact]
    public void MixedAbsenceAndBelowQualityWithSpotifyIdentity_StatesTheQualityLimitNotAbsence()
    {
        var payload = new SoulseekQueueItem
        {
            SpotifyId = "7ybEwT5YLzprwTXO0LfLPm",
            FallbackPlan =
            [
                new("step-0", "qobuz", "7", [], "isrc"),
                new("step-1", "tidal", "LOSSLESS", [], "isrc")
            ],
            FallbackHistory =
            [
                new("step-0", "skipped", "unavailable", "qobuz quality=7: recording absent"),
                new("step-1", "skipped", "quality_below_requested", "tidal quality=LOSSLESS: below request")
            ]
        };
        var method = typeof(EngineFallbackCoordinator).GetMethod("BuildExhaustionMessage", BindingFlags.NonPublic | BindingFlags.Static)!;
        var line = (string)method.Invoke(null, new object[] { payload, "qobuz" })!;

        Assert.Contains("at the selected quality", line, StringComparison.Ordinal);
        Assert.DoesNotContain("not on any enabled download source", line, StringComparison.Ordinal);
    }

    [Fact]
    public void UnresolvedIdentitiesNeverBecomeASpotifyOnlyVerdict()
    {
        // An unresolved identity means the engine could not answer for this recording - not
        // that the recording is absent from the source. The clarification must stay reserved
        // for conclusive absence, or a lookup outage becomes fabricated absence.
        var payload = new SoulseekQueueItem
        {
            SpotifyId = "7ybEwT5YLzprwTXO0LfLPm",
            FallbackPlan =
            [
                new("step-0", "qobuz", "7", [], "isrc"),
                new("step-1", "tidal", "LOSSLESS", [], "isrc"),
                new("step-2", "amazon", "HD_FLAC", [], "isrc")
            ],
            FallbackHistory =
            [
                new("step-0", "skipped", "identity_unresolved", "qobuz quality=7: qobuz-unresolved"),
                new("step-1", "skipped", "identity_unresolved", "tidal quality=LOSSLESS: tidal-unresolved"),
                new("step-2", "skipped", "identity_unresolved", "amazon-unresolved")
            ]
        };
        var method = typeof(EngineFallbackCoordinator).GetMethod("BuildExhaustionMessage", BindingFlags.NonPublic | BindingFlags.Static)!;
        var line = (string)method.Invoke(null, new object[] { payload, "qobuz" })!;

        Assert.DoesNotContain("not on any enabled download source", line, StringComparison.Ordinal);
        Assert.DoesNotContain("Spotify only", line, StringComparison.Ordinal);
    }

    [Fact]
    public void AnOperationalFailureNeverBecomesASpotifyOnlyVerdict()
    {
        var payload = new SoulseekQueueItem
        {
            SpotifyId = "7ybEwT5YLzprwTXO0LfLPm",
            FallbackPlan =
            [
                new("step-0", "qobuz", "7", [], "isrc"),
                new("step-1", "tidal", "LOSSLESS", [], "isrc")
            ],
            FallbackHistory =
            [
                new("step-0", "skipped", "identity_unresolved", "qobuz-unresolved"),
                // A catalogue the app could not reach is not evidence of absence.
                new("step-1", "skipped", "catalog_lookup_failed", "Qobuz catalog lookup failed: 403")
            ]
        };
        var method = typeof(EngineFallbackCoordinator).GetMethod("BuildExhaustionMessage", BindingFlags.NonPublic | BindingFlags.Static)!;
        var line = (string)method.Invoke(null, new object[] { payload, "qobuz" })!;

        Assert.DoesNotContain("Spotify only", line, StringComparison.Ordinal);
    }

    [Fact]
    public void TheDetailIsWrittenToTheLogSoShorteningTheLineLosesNothing()
    {
        var coordinator = Source("DeezSpoTag.Services/Download/Fallback/EngineFallbackCoordinator.cs");

        Assert.Contains("Fallback exhausted detail for {request.QueueUuid}: {exhausted.FallbackHistory[^1].Detail}", coordinator, StringComparison.Ordinal);
    }

    [Fact]
    public void SoulseekFailureLinesAreOneShortSentenceEach()
    {
        // Every line the Soulseek path can put on an item, checked by hand against the same rule. The transfer
        // wording is asserted by SoulseekTransferRecoveryGuardrailTest; this holds the length and the shape.
        var lines = new[]
        {
            "Soulseek could not deliver the file.",
            "Soulseek started no transfer.",
            "Soulseek had no matching copy.",
            "Soulseek lost track of the transfer.",
            "Soulseek finished but left no file.",
            "Soulseek peer sent no data.",
            "Soulseek peer stopped at 35.8%."
        };

        foreach (var line in lines)
        {
            Assert.False(line.Contains('\n'));
            Assert.True(line.Length <= MaxLineLength, $"Too long ({line.Length}): {line}");
            Assert.DoesNotContain(". ", line, StringComparison.Ordinal);
        }
    }

    /// <summary>The line the item's error column will actually hold.</summary>
    private static string Line(string errorClass)
        => Exhaust(errorClass, "Soulseek");

    private static string Exhaust(string errorClass, string engine)
    {
        var payload = new SoulseekQueueItem();
        if (!string.IsNullOrEmpty(errorClass))
        {
            payload.FallbackHistory.Add(new FallbackAttempt(
                "step-0",
                "failed",
                errorClass,
                "the detail, which the log keeps"));
        }

        var build = typeof(EngineFallbackCoordinator)
            .GetMethod("BuildExhaustionMessage", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("BuildExhaustionMessage is gone; the copy it holds has moved.");

        return (string)build.Invoke(null, [payload, engine])!;
    }

    private static string Source(string relativePath)
        => File.ReadAllText(Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory,
            "../../../..",
            relativePath)));
}
