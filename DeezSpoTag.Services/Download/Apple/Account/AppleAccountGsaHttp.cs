// Ported from amcore-hiro-go v1.2.0 account/apple_roots.go (host checks,
// root validation, GSA redirect restriction; PEM bundle in
// AppleAccountAppleRoots.cs). SyngUp/amcore-hiro-go commit
// b7345e4325ddd281b621d4f9f2cde5058dc361b0. Modified 2026-12-12: translated
// from Go to C# (HttpClientHandler certificate validation). Upstream is
// licensed under the GNU AGPL v3; see LICENSE.amcore-hiro-go.txt in the
// sibling FairPlay directory.

using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace DeezSpoTag.Services.Download.Apple.Account;

internal static class AppleAccountGsaHttp
{
    private static readonly Lazy<X509Certificate2Collection> AppleRoots = new(LoadAppleRoots);

    /// <summary>
    /// Reports whether the host is an Apple GSA/GSD endpoint served under
    /// Apple's private Root CAs.
    /// </summary>
    internal static bool IsAppleGsaHost(string? host)
    {
        var normalized = NormalizeHost(host);
        return normalized is "gsa.apple.com" or "gsas.apple.com" or "gsd.apple.com"
            || normalized.EndsWith(".gsa.apple.com", StringComparison.Ordinal)
            || normalized.EndsWith(".gsd.apple.com", StringComparison.Ordinal);
    }

    internal static bool IsAppleHost(string? host)
    {
        var normalized = NormalizeHost(host);
        return normalized == "apple.com" || normalized.EndsWith(".apple.com", StringComparison.Ordinal);
    }

    private static string NormalizeHost(string? host)
        => (host?.Trim().TrimEnd('.') ?? string.Empty).ToLowerInvariant();

    private static X509Certificate2Collection LoadAppleRoots()
    {
        var roots = new X509Certificate2Collection();
        foreach (var chunk in AppleAccountAppleRoots.Pem.Split("-----BEGIN CERTIFICATE-----"))
        {
            var base64 = chunk.Split("-----END CERTIFICATE-----")[0];
            var compact = new string(base64.Where(c => !char.IsWhiteSpace(c)).ToArray());
            if (compact.Length == 0)
            {
                continue;
            }

            roots.Add(X509CertificateLoader.LoadCertificate(Convert.FromBase64String(compact)));
        }

        return roots;
    }

    /// <summary>
    /// Creates an HttpClient scoped to Apple GSA provisioning endpoints:
    /// trusts Apple's embedded roots and refuses redirects off GSA hosts.
    /// Caller disposes the client.
    /// </summary>
    internal static HttpClient CreateGsaHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            ServerCertificateCustomValidationCallback = (_, cert, chain, errors) =>
                ValidateWithAppleRootsHost(cert, chain, errors),
        };
        var redirectHandler = new GsaRedirectHandler(handler);
        return new HttpClient(redirectHandler) { Timeout = TimeSpan.FromSeconds(30) };
    }

    private static bool ValidateWithAppleRootsHost(X509Certificate2? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (certificate is null)
        {
            return false;
        }

        if (errors == SslPolicyErrors.None)
        {
            return true;
        }

        using var customChain = new X509Chain();
        customChain.ChainPolicy.ExtraStore.AddRange(AppleRoots.Value);
        customChain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        customChain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        customChain.ChainPolicy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority;
        return customChain.Build(certificate);
    }

    internal static string AnnotateGsaTlsError(Exception exception)
    {
        if (exception.Message.Contains("certificate", StringComparison.OrdinalIgnoreCase)
            || exception.InnerException?.Message.Contains("certificate", StringComparison.OrdinalIgnoreCase) == true)
        {
            return $"{exception.Message} (Apple GSA private root CA verification failed; update client if Apple rotated its root CA)";
        }

        return exception.Message;
    }

    private sealed class GsaRedirectHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var current = request;
            for (var redirects = 0; ; redirects++)
            {
                var response = await base.SendAsync(current, cancellationToken);
                if (response.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Found
                    or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect))
                {
                    return response;
                }

                var location = response.Headers.Location;
                if (location is null)
                {
                    return response;
                }

                var target = new Uri(current.RequestUri!, location);
                if (!string.Equals(target.Scheme, "https", StringComparison.OrdinalIgnoreCase)
                    || !IsAppleGsaHost(target.Host))
                {
                    throw new InvalidOperationException(
                        $"auth: refusing GSA redirect to non-GSA target \"{target.Host}\"");
                }

                if (redirects >= 10)
                {
                    throw new InvalidOperationException("stopped after 10 redirects");
                }

                response.Dispose();
                var next = new HttpRequestMessage(
                    response.StatusCode == HttpStatusCode.SeeOther ? HttpMethod.Get : current.Method,
                    target);
                foreach (var header in current.Headers)
                {
                    if (!string.Equals(header.Key, "Host", StringComparison.OrdinalIgnoreCase))
                    {
                        next.Headers.TryAddWithoutValidation(header.Key, header.Value);
                    }
                }

                if (current.Content is not null && next.Method != HttpMethod.Get)
                {
                    next.Content = new StreamContent(await current.Content.ReadAsStreamAsync(cancellationToken));
                    foreach (var header in current.Content.Headers)
                    {
                        next.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
                    }
                }

                current = next;
            }
        }
    }
}
