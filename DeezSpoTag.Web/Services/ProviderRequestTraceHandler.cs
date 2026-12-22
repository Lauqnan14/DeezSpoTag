using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DeezSpoTag.Web.Services;

/// <summary>
/// TEMPORARY INVESTIGATION DIAGNOSTIC (not for commit).
/// Appends one JSON line per outbound provider request to the file named by the
/// <c>DEEZSPOTAG_HTTP_TRACE</c> environment variable. Inert when the variable is unset.
/// Records method, host, path, redacted query parameters, response status, elapsed time
/// and response size - never request/response bodies, headers or media bytes.
/// </summary>
public sealed class ProviderRequestTraceHandler : DelegatingHandler
{
    private const string TracePathVariable = "DEEZSPOTAG_HTTP_TRACE";
    private static readonly object WriteLock = new();
    private static readonly string[] SensitiveKeyFragments =
    [
        "token", "secret", "sig", "session", "auth", "key", "password", "cookie", "grant", "credential", "jwt"
    ];

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var tracePath = Environment.GetEnvironmentVariable(TracePathVariable);
        if (string.IsNullOrWhiteSpace(tracePath))
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }

        var started = DateTimeOffset.UtcNow;
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            stopwatch.Stop();
            Write(tracePath, started, request, response.StatusCode, stopwatch.Elapsed, response.Content?.Headers.ContentLength, response.Content?.Headers.ContentType?.ToString());
            return response;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            stopwatch.Stop();
            Write(tracePath, started, request, null, stopwatch.Elapsed, null, null, ex.GetType().Name);
            throw;
        }
    }

    private static void Write(
        string tracePath,
        DateTimeOffset started,
        HttpRequestMessage request,
        System.Net.HttpStatusCode? status,
        TimeSpan elapsed,
        long? responseBytes,
        string? contentType,
        string? error = null)
    {
        var uri = request.RequestUri;
        var record = new JsonObject
        {
            ["ts"] = started.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            ["ms"] = (long)elapsed.TotalMilliseconds,
            ["method"] = request.Method.Method,
            ["host"] = uri?.Host ?? string.Empty,
            ["path"] = uri?.AbsolutePath ?? string.Empty,
            ["query"] = RedactQuery(uri?.Query),
            ["status"] = status is null ? null : (int)status.Value,
            ["responseBytes"] = responseBytes,
            ["contentType"] = contentType,
            ["error"] = error
        };

        var line = record.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
        lock (WriteLock)
        {
            File.AppendAllText(tracePath, line + Environment.NewLine, Encoding.UTF8);
        }
    }

    /// <summary>Parses a raw query string and masks values of credential-shaped keys.</summary>
    internal static JsonObject RedactQuery(string? rawQuery)
    {
        var result = new JsonObject();
        if (string.IsNullOrWhiteSpace(rawQuery))
        {
            return result;
        }

        foreach (var pair in rawQuery.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=');
            var key = separator < 0 ? pair : pair[..separator];
            var value = separator < 0 ? string.Empty : pair[(separator + 1)..];
            var decodedKey = Uri.UnescapeDataString(key);
            var isSensitive = SensitiveKeyFragments.Any(fragment =>
                decodedKey.Contains(fragment, StringComparison.OrdinalIgnoreCase));
            result[decodedKey] = isSensitive ? "***" : Uri.UnescapeDataString(value.Replace('+', ' '));
        }

        return result;
    }
}
