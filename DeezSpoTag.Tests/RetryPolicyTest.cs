using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading.Tasks;
using DeezSpoTag.Services.Download.Utils;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class RetryPolicyTest
{
    [Fact]
    public void IsTransient_ReturnsTrue_ForTransientHttpStatusCodes()
    {
        var ex = new HttpRequestException("rate limited", null, HttpStatusCode.TooManyRequests);

        var transient = RetryPolicy.IsTransient(ex);

        Assert.True(transient);
    }

    [Fact]
    public void IsTransient_ReturnsTrue_ForTimeoutAndCancellation()
    {
        Assert.True(RetryPolicy.IsTransient(new TaskCanceledException("cancelled")));
        Assert.True(RetryPolicy.IsTransient(new TimeoutException("timeout")));
    }

    [Fact]
    public void IsTransient_ReturnsTrue_ForSocketWrappedInIOException()
    {
        var ex = new IOException("io failed", new SocketException((int)SocketError.TimedOut));

        var transient = RetryPolicy.IsTransient(ex);

        Assert.True(transient);
    }

    [Fact]
    public void IsTransient_ReturnsTrue_ForNestedTransientInnerException()
    {
        var ex = new InvalidOperationException(
            "outer",
            new InvalidOperationException(
                "middle",
                new TaskCanceledException("cancelled")));

        var transient = RetryPolicy.IsTransient(ex);

        Assert.True(transient);
    }

    [Fact]
    public void IsTransient_ReturnsTrue_ForAggregateContainingTransientException()
    {
        var aggregate = new AggregateException(
            new InvalidOperationException("non-transient"),
            new TimeoutException("transient"));

        var transient = RetryPolicy.IsTransient(aggregate);

        Assert.True(transient);
    }

    [Fact]
    public void IsTransient_ReturnsFalse_ForNonTransientException()
    {
        var ex = new InvalidOperationException("not transient");

        var transient = RetryPolicy.IsTransient(ex);

        Assert.False(transient);
    }

    // ---------------------------------------------------------- identity-recovery retry stage

    [Theory]
    [InlineData(0, 0, 3, false)] // original attempt: no recovery stage yet
    [InlineData(1, 1, 3, false)] // retry 1 is metadata recovery, not alternative-release search
    [InlineData(2, 1, 3, true)]
    [InlineData(2, 2, 3, true)]
    [InlineData(2, 0, 3, false)] // a generation without a consumed attempt is not a stage
    [InlineData(2, 4, 3, false)] // beyond the user's configured retry budget
    [InlineData(2, 2, 0, false)] // retries disabled by the user
    public void RetryBudgetPermitsAlternativeReleaseSearch_OnlyWithinTheConfiguredBudget(
        int generation, int attempts, int maxRetries, bool expected)
        => Assert.Equal(expected,
            DeezSpoTag.Services.Download.Fallback.FallbackFailureClassifier
                .RetryBudgetPermitsAlternativeReleaseSearch(generation, attempts, maxRetries));

    [Fact]
    public void RetryPreparationPreservesApprovedMappingsAndPreparationStage()
    {
        var payload = new System.Text.Json.Nodes.JsonObject
        {
            ["ResolutionStatus"] = "resolved",
            ["SpotifyId"] = "1XkM4rDtS1Jd5ZYFYRndAI",
            ["QobuzId"] = "474717409",
            ["MatrixOutcomes"] = new System.Text.Json.Nodes.JsonArray(
                new System.Text.Json.Nodes.JsonObject
                {
                    ["Platform"] = "qobuz",
                    ["Status"] = DeezSpoTag.Services.Download.Queue.MatrixPlatformOutcome.Resolved
                }),
            ["IdentityPreparationStage"] =
                DeezSpoTag.Services.Download.Queue.QueuePreResolutionPayload.MetadataRecoveryComplete,
            ["AcquisitionStage"] = "downloading_audio"
        };
        var reset = typeof(DeezSpoTag.Services.Download.Shared.DeezSpoTagApp)
            .GetMethod("ResetPayloadRetryState", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;

        reset.Invoke(null, [payload, true]);

        // A new retry generation never clears completed original mappings or the recovery stage.
        Assert.Equal("1XkM4rDtS1Jd5ZYFYRndAI", payload["SpotifyId"]?.ToString());
        Assert.Equal("474717409", payload["QobuzId"]?.ToString());
        Assert.Single(payload["MatrixOutcomes"]!.AsArray());
        Assert.Equal(
            DeezSpoTag.Services.Download.Queue.QueuePreResolutionPayload.MetadataRecoveryComplete,
            payload["IdentityPreparationStage"]?.ToString());
        // Operational state is what the retry resets.
        Assert.Equal(string.Empty, payload["ResolutionStatus"]?.ToString());
    }
}
