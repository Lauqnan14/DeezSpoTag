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
            var released = string.IsNullOrWhiteSpace(verificationUrl)
                ? await PublicApiVerificationRetry.OnVerifiedAsync(
                    source, serviceProvider, cancellationToken, deferRetry, verifiedProviders)
                : 0;
            return new OkObjectResult(new
            {
                authenticated = string.IsNullOrWhiteSpace(verificationUrl),
                verificationUrl,
                releasedFailedItems = released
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
    }
}
