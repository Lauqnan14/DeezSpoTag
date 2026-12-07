using DeezSpoTag.Services.Download.Shared;
using Microsoft.AspNetCore.Mvc;

namespace DeezSpoTag.Web.Services;

/// <summary>
/// The one implementation of "start public download verification" shared by the Amazon,
/// Qobuz, and Tidal download controllers. Providers supply their source name and how to
/// begin verification; the response shape and rate-limit behavior are identical.
/// </summary>
public static class PublicApiVerificationStart
{
    public static async Task<IActionResult> StartAsync(
        string source,
        Func<CancellationToken, string?, Task<string?>> beginVerification,
        IServiceProvider serviceProvider,
        string publicAppBaseUrl,
        CancellationToken cancellationToken,
        bool deferRetry = false,
        string? verifiedProviders = null)
    {
        try
        {
            var verificationUrl = await beginVerification(cancellationToken, publicAppBaseUrl);
            var outcome = string.IsNullOrWhiteSpace(verificationUrl)
                ? await PublicApiVerificationRetry.OnVerifiedDetailedAsync(
                    source, serviceProvider, cancellationToken, deferRetry, verifiedProviders)
                : new DeezSpoTag.Services.Download.Queue.VerificationRetryService.RecoveryOutcome(0, false);
            return new OkObjectResult(new
            {
                authenticated = string.IsNullOrWhiteSpace(verificationUrl),
                verificationUrl,
                releasedFailedItems = outcome.Released,
                recoveryFailed = outcome.Failed
            });
        }
        catch (ZarzSessionRateLimitException ex)
        {
            return new ObjectResult(new
            {
                authenticated = false,
                error = ex.Message,
                retryAfterSeconds = ex.RetryAfterSeconds
            })
            {
                StatusCode = StatusCodes.Status429TooManyRequests
            };
        }
        catch (InvalidOperationException ex)
        {
            // Bootstrap/exchange gateway failures (e.g. transient 503 "Temporarily busy"
            // after bounded retries) surface as a JSON 502 the verify UI can retry from,
            // instead of an unhandled 500 HTML page.
            return new ObjectResult(new
            {
                authenticated = false,
                error = ex.Message
            })
            {
                StatusCode = StatusCodes.Status502BadGateway
            };
        }
    }
}
