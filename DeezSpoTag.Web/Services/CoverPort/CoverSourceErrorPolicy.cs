using Microsoft.Extensions.Logging;

namespace DeezSpoTag.Web.Services.CoverPort;

/// <summary>
/// The single implementation of cover-source failure handling. A canceled read with a live
/// cancellation request still propagates; timeouts and provider failures leave the source with
/// no candidates, logging only when debug logging is enabled.
/// </summary>
internal static class CoverSourceErrorPolicy
{
    public static IReadOnlyList<CoverCandidate> HandleTimeout(ILogger logger, OperationCanceledException exception)
    {
        if (logger.IsEnabled(LogLevel.Debug))
        {
            logger.LogDebug(exception, "Cover source request timed out");
        }
        return Array.Empty<CoverCandidate>();
    }

    public static IReadOnlyList<CoverCandidate> HandleFailure(
        ILogger logger,
        Exception exception,
        string message,
        params object?[] arguments)
    {
        if (logger.IsEnabled(LogLevel.Debug))
        {
            logger.LogDebug(exception, message, arguments);
        }
        return Array.Empty<CoverCandidate>();
    }
}
