// Ported from amcore-hiro-go v1.2.0 account/clock.go.
// SyngUp/amcore-hiro-go commit b7345e4325ddd281b621d4f9f2cde5058dc361b0.
// Modified 2026-12-12: translated from Go to C#. Upstream is licensed under
// the GNU AGPL v3; see LICENSE.amcore-hiro-go.txt in the sibling FairPlay
// directory.

using System.Globalization;
using System.Net.Http.Headers;

namespace DeezSpoTag.Services.Download.Apple.Account;

internal static class AppleAccountClock
{
    private static readonly HashSet<string> AuthoritativeHosts = new(StringComparer.Ordinal)
    {
        "play.itunes.apple.com",
        "buy.itunes.apple.com",
        "init.itunes.apple.com",
        "auth.itunes.apple.com",
        "gsa.apple.com",
        "idmsa.apple.com",
        "setup.icloud.com",
    };

    /// <summary>
    /// Reports whether the URL and response headers represent a non-cached
    /// Apple store/auth endpoint safe for OTP clock synchronization. Stale
    /// CDN/cached responses (Age &gt; 0 or X-Cache* containing "hit") and
    /// non-store/auth hosts are rejected.
    /// </summary>
    internal static bool IsClockAuthoritativeResponse(string? rawUrl, HttpResponseHeaders? headers)
    {
        if (!Uri.TryCreate(rawUrl?.Trim(), UriKind.Absolute, out var uri))
        {
            return false;
        }

        var host = uri.Host.Trim().TrimEnd('.').ToLowerInvariant();
        if (host.Length == 0)
        {
            return false;
        }

        var isPlayBuyAuth = System.Text.RegularExpressions.Regex.IsMatch(
            host, @"^p\d+-(buy|play|auth)\.itunes\.apple\.com$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!AuthoritativeHosts.Contains(host) && !isPlayBuyAuth)
        {
            return false;
        }

        if (headers is null)
        {
            return true;
        }

        if (headers.TryGetValues("Age", out var ages))
        {
            foreach (var age in ages)
            {
                if (double.TryParse(age.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value > 0)
                {
                    return false;
                }
            }
        }

        foreach (var key in new[] { "X-Cache", "X-Cache-Lookup" })
        {
            if (headers.TryGetValues(key, out var values))
            {
                var hit = values.Any(v => v.Contains("hit", StringComparison.OrdinalIgnoreCase));
                if (hit)
                {
                    return false;
                }
            }
        }

        return true;
    }
}
