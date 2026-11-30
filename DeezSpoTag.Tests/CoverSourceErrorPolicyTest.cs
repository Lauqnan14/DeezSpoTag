using System;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;
using DeezSpoTag.Web.Services.CoverPort;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class CoverSourceErrorPolicyTest
{
    [Fact]
    public void HandleTimeout_ReturnsNoCandidates()
    {
        var logger = new RecordingLogger();
        var result = CoverSourceErrorPolicy.HandleTimeout(logger, new OperationCanceledException("timeout"));
        Assert.Empty(result);
    }

    [Fact]
    public void HandleTimeout_LogsOnlyWhenDebugIsEnabled()
    {
        var silent = new RecordingLogger { DebugEnabled = false };
        CoverSourceErrorPolicy.HandleTimeout(silent, new OperationCanceledException());
        Assert.Empty(silent.Messages);

        var verbose = new RecordingLogger { DebugEnabled = true };
        CoverSourceErrorPolicy.HandleTimeout(verbose, new OperationCanceledException());
        Assert.Contains("Cover source request timed out", Assert.Single(verbose.Messages), StringComparison.Ordinal);
    }

    [Fact]
    public void HandleFailure_PreservesProviderMessageAndArguments()
    {
        var logger = new RecordingLogger { DebugEnabled = true };
        var result = CoverSourceErrorPolicy.HandleFailure(
            logger, new InvalidOperationException("boom"), "Discogs cover search failed for {Artist} - {Album}", "Artist", "Album");
        Assert.Empty(result);
        Assert.Contains("Discogs cover search failed for Artist - Album", Assert.Single(logger.Messages), StringComparison.Ordinal);
    }

    private sealed class RecordingLogger : ILogger
    {
        public bool DebugEnabled { get; set; }
        public List<string> Messages { get; } = new();

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => new Scope();
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Debug && DebugEnabled;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                Messages.Add(formatter(state, exception));
            }
        }

        private sealed class Scope : IDisposable
        {
            public void Dispose() { }
        }
    }
}
