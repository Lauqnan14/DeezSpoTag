using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Linq;
using System.Text.RegularExpressions;
using System.Collections.Concurrent;
using System.Net;
using System.Globalization;
using System.Security.Cryptography;
using IOFile = System.IO.File;
using DeezSpoTag.Core.Utils;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Metadata.Qobuz;
using DeezSpoTag.Services.Download.Shared.Utils;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using DeezSpoTag.Integrations.Qobuz;
using DeezSpoTag.Services.Download.Utils;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Utils;

namespace DeezSpoTag.Services.Download.Qobuz;

public interface IQobuzDownloadService
{
    Task<ZarzSessionStatus> GetPublicDownloadSessionStatusAsync(CancellationToken cancellationToken)
        => Task.FromResult(new ZarzSessionStatus(false, "missing", null, DateTimeOffset.UtcNow));

    Task<bool> HasPublicDownloadSessionAsync(CancellationToken cancellationToken);
    Task<bool> PeekPublicDownloadSessionAsync(CancellationToken cancellationToken);

    /// <summary>Background keep-alive for a verified stored session (see ZarzSessionClient.RefreshSessionIfDueAsync). Default no-op for hosts without a Zarz client.</summary>
    Task<bool> RefreshPublicDownloadSessionIfDueAsync(CancellationToken cancellationToken)
        => Task.FromResult(false);
    Task<string?> BeginPublicDownloadVerificationAsync(
        CancellationToken cancellationToken,
        string? publicAppBaseUrl = null);
    Task CompletePublicDownloadVerificationAsync(string grant, CancellationToken cancellationToken);
    Task<QobuzQualityResolution?> ResolveQualityAsync(long trackId, string qualityCode, CancellationToken cancellationToken);
    Task<string> DownloadByUrlAsync(QobuzDownloadRequest request, CancellationToken cancellationToken);
}

public sealed record QobuzQualityResolution(
    long TrackId,
    string QualityCode,
    string AvailableQualityCode,
    string DownloadUrl,
    int BitDepth,
    double SamplingRate,
    string Provider);

public sealed class QobuzDownloadService : IQobuzDownloadService
{
    private static readonly string ZarzBaseUrl = new UriBuilder(Uri.UriSchemeHttps, "api.zarz.moe")
    {
        Path = "v2"
    }.Uri.AbsoluteUri;
    private const string ZarzDownloadPath = "/dl/qbz";
    private const string ZarzAppVersion = "qobuz-web@1.2.21";
    private const string ApplicationJsonContentType = "application/json";
    private const string DownloadUrlUnavailableMessage = "Qobuz download URL not available";

    /// <summary>
    ///     Qobuz's own source id, taken from the canonical definition rather than spelled out.
    /// </summary>
    /// <remarks>
    ///     Every call below hands this to the shared Zarz session coordinator, which keys its
    ///     session record and its verification grant by source id. A copy of this literal that
    ///     drifted would store the session under a key nothing reads back, and every request would
    ///     look like it had no session.
    /// </remarks>
    private const string QobuzSource = DownloadTagSourceHelper.QobuzSource;
    private const string FlacExtension = ".flac";
    private const string BrowserUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/144.0.0.0 Safari/537.36";
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);
    private const int MaxConcurrentProviderResolutions = 2;
    private static readonly SemaphoreSlim ProviderResolutionGate = new(MaxConcurrentProviderResolutions, MaxConcurrentProviderResolutions);
    private static readonly string[] ProviderUrlPropertyNames = ["url", "download_url", "link"];
    private static readonly (int Start, int End)[] ExtendedLatinRanges =
    {
        (0x0100, 0x024F),
        (0x1E00, 0x1EFF),
        (0x00C0, 0x00FF)
    };
    private static readonly (int Start, int End)[] NonLatinScriptRanges =
    {
        (0x4E00, 0x9FFF),
        (0x3040, 0x309F),
        (0x30A0, 0x30FF),
        (0xAC00, 0xD7AF),
        (0x0600, 0x06FF),
        (0x0400, 0x04FF)
    };

    private readonly ILogger<QobuzDownloadService> _logger;
    private readonly HttpClient _apiClient;
    private readonly HttpClient _downloadClient;
    private readonly IQobuzPublicProviderRegistry _publicProviderRegistry;
    private readonly ZarzSessionClient _zarz;

    public QobuzDownloadService(
        ILogger<QobuzDownloadService> logger,
        IOptions<QobuzApiConfig> qobuzOptions,
        IQobuzCredentialProvider credentialProvider,
        ZarzSignedSessionCoordinator zarzSessions,
        IQobuzPublicProviderRegistry? publicProviderRegistry = null,
        Func<ZarzSessionClientOptions>? zarzOptionsResolver = null)
    {
        _logger = logger;
        _publicProviderRegistry = publicProviderRegistry
            ?? throw new ArgumentNullException(nameof(publicProviderRegistry));
        _apiClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(60)
        };
        _apiClient.DefaultRequestHeaders.UserAgent.ParseAdd(BrowserUserAgent);
        _apiClient.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue(ApplicationJsonContentType));
        _downloadClient = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(5)
        };
        _downloadClient.DefaultRequestHeaders.UserAgent.ParseAdd(BrowserUserAgent);
        _zarz = new ZarzSessionClient(
            new ZarzSessionClientOptions(
                QobuzSource, "Qobuz", ZarzAppVersion, ZarzBaseUrl, ZarzDownloadPath, "qbz",
                ZarzSignedSessionContract.BuildBootstrapQuery,
                ZarzSignedSessionContract.ResolveVerificationUrl,
                ZarzSignedSessionContract.ExchangeGrantAsync,
                ZarzSignedSessionContract.RefreshPath),
            () => _apiClient, zarzSessions, zarzOptionsResolver,
            (stage, elapsedMs, succeeded) =>
            {
                _logger.LogInformation(
                    "Qobuz acquisition {Stage} elapsedMs={ElapsedMs} succeeded={Succeeded}",
                    stage, elapsedMs, succeeded);
                DeezSpoTag.Services.Download.Shared.DownloadStageMetrics.Record(
                    "acquisition_" + stage, elapsedMs);
            });
    }

    public async Task<string> DownloadByUrlAsync(QobuzDownloadRequest request, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(request.OutputDir);

        var sourceUrl = request.TrackUrl ?? request.ServiceUrl;
        var trackId = TryExtractTrackId(sourceUrl);
        if (trackId == null || trackId <= 0)
        {
            throw new InvalidOperationException("Qobuz download requires a valid track URL.");
        }

        var expectedPath = BuildSanitizedOutputPath(request, FlacExtension);
        var outputPath = expectedPath;
        await DownloadTrackWithProviderFallbackAsync(trackId.Value, request, outputPath, cancellationToken);
        return outputPath;
    }

    private async Task NotifySelectedQualityAsync(QobuzDownloadRequest request, string selectedQuality)
    {
        if (string.IsNullOrWhiteSpace(selectedQuality) || request.SelectedQualityCallback == null)
        {
            return;
        }

        try
        {
            await request.SelectedQualityCallback(selectedQuality);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Qobuz selected-quality callback failed for quality {Quality}", selectedQuality);
        }
    }

    private static long? TryExtractTrackId(string trackUrl)
    {
        if (string.IsNullOrWhiteSpace(trackUrl))
        {
            return null;
        }

        if (Uri.TryCreate(trackUrl, UriKind.Absolute, out var parsed))
        {
            var host = parsed.Host ?? string.Empty;
            if (host.Contains("qobuz.com", StringComparison.OrdinalIgnoreCase))
            {
                // Accept both locale and non-locale forms:
                // - https://www.qobuz.com/us-en/album/.../track/<id>
                // - https://open.qobuz.com/track/<id>
                // - https://play.qobuz.com/track/<id>
                var pathMatch = Regex.Match(
                    parsed.AbsolutePath,
                    @"(?:^|/)track/(?<id>\d+)(?:/|$)",
                    RegexOptions.IgnoreCase,
                    RegexTimeout);
                if (pathMatch.Success && long.TryParse(pathMatch.Groups["id"].Value, out var pathTrackId))
                {
                    return pathTrackId;
                }
            }
        }

        var match = Regex.Match(
            trackUrl,
            @"(?:qobuz\.com\/.*\/track\/|play\.qobuz\.com\/track\/|open\.qobuz\.com\/track\/)(?<id>\d+)",
            RegexOptions.IgnoreCase,
            RegexTimeout);
        if (!match.Success || !long.TryParse(match.Groups["id"].Value, out var trackId))
        {
            return null;
        }

        return trackId;
    }

    private static string BuildSanitizedOutputPath(QobuzDownloadRequest request, string extension)
    {
        var outputPathContext = new AudioFilePathHelper.AudioPathContext
        {
            OutputDir = request.OutputDir,
            Title = DownloadFileUtilities.SanitizeFilename(request.TrackName),
            Artist = DownloadFileUtilities.SanitizeFilename(request.ArtistName),
            Album = DownloadFileUtilities.SanitizeFilename(request.AlbumName),
            AlbumArtist = DownloadFileUtilities.SanitizeFilename(request.AlbumArtist),
            ReleaseDate = request.ReleaseDate,
            TrackNumber = request.SpotifyTrackNumber,
            DiscNumber = request.SpotifyDiscNumber,
            FilenameFormat = request.FilenameFormat,
            IncludeTrackNumber = request.IncludeTrackNumber,
            Position = request.Position,
            UseAlbumTrackNumber = request.UseAlbumTrackNumber,
            Sanitize = static value => value
        };
        return AudioFilePathHelper.BuildOutputPath(outputPathContext, extension);
    }

    private async Task DownloadTrackWithProviderFallbackAsync(
        long trackId,
        QobuzDownloadRequest request,
        string outputPath,
        CancellationToken cancellationToken)
    {
        await EnsureFinalDestinationAllowedAsync(request, outputPath, cancellationToken);

        var requestedQuality = NormalizeQobuzQualityCode(request.Quality);
        Exception? lastFailure = null;

        var qualityCode = requestedQuality;
        var reusableAttempt = await TryReusableResolutionAsync(trackId, qualityCode, request, outputPath, cancellationToken)
            .ConfigureAwait(false);
        if (reusableAttempt.Succeeded)
        {
            return;
        }
        if (reusableAttempt.Failure is not null)
        {
            lastFailure = reusableAttempt.Failure;
        }

        var providers = await BuildPublicProvidersAsync(trackId, qualityCode, cancellationToken);
        if (providers.Length == 0)
        {
            lastFailure ??= new InvalidOperationException("No Qobuz public download provider is currently available.");
        }
        else
        {
            foreach (var provider in providers)
            {
                var attempt = await TryDownloadWithProviderAsync(
                    provider,
                    trackId,
                    qualityCode,
                    request,
                    outputPath,
                    cancellationToken);
                if (attempt.Succeeded)
                {
                    return;
                }

                if (attempt.Failure != null)
                {
                    lastFailure = attempt.Failure;
                }
            }
        }

        if (lastFailure != null)
        {
            throw lastFailure;
        }

        throw new InvalidOperationException(DownloadUrlUnavailableMessage);
    }

    private async Task<ProviderDownloadAttempt> TryReusableResolutionAsync(
        long trackId,
        string qualityCode,
        QobuzDownloadRequest request,
        string outputPath,
        CancellationToken cancellationToken)
    {
        var resolution = request.ResolvedQuality;
        if (resolution is null || !IsReusableResolution(resolution, trackId, qualityCode))
        {
            return new ProviderDownloadAttempt(false, null);
        }

        request.Quality = qualityCode;
        await NotifySelectedQualityAsync(request, qualityCode);
        try
        {
            await ExecuteDownloadAndTagAsync(new DownloadExecutionContext
            {
                DownloadUrl = resolution.DownloadUrl,
                OutputPath = outputPath,
                Request = request
            }, cancellationToken);
            return new ProviderDownloadAttempt(true, null);
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized
            or HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            // Re-resolve an expired preflight URL through the existing providers, retaining this exact plan quality.
            request.ResolvedQuality = null;
            return new ProviderDownloadAttempt(false, ex);
        }
    }

    public async Task<QobuzQualityResolution?> ResolveQualityAsync(
        long trackId,
        string qualityCode,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (trackId <= 0)
        {
            return null;
        }

        var normalizedQuality = NormalizeQobuzQualityCode(qualityCode);
        var failures = new List<Exception>();
        foreach (var provider in await BuildPublicProvidersAsync(trackId, normalizedQuality, cancellationToken))
        {
            if (await _publicProviderRegistry.IsCoolingDownAsync(provider.Id, cancellationToken))
            {
                failures.Add(await CreateCooldownFailureAsync(provider, cancellationToken));
                continue;
            }

            var attempt = await TryResolveProviderAsync(
                provider,
                trackId,
                normalizedQuality,
                cancellationToken);
            if (attempt.Failure != null)
            {
                failures.Add(attempt.Failure);
            }
            if (attempt.Resolution != null)
            {
                return attempt.Resolution;
            }
        }

        if (failures.Count > 0)
        {
            throw new AggregateException("Qobuz stream quality resolution failed: "
                + string.Join("; ", failures.Select(static failure => failure.Message)), failures);
        }
        return null;
    }

    private static bool IsReusableResolution(
        QobuzQualityResolution? resolution,
        long trackId,
        string qualityCode)
        => resolution != null
           && !string.Equals(resolution.Provider, "official", StringComparison.OrdinalIgnoreCase)
           && resolution.TrackId == trackId
           && string.Equals(
               NormalizeQobuzQualityCode(resolution.QualityCode),
               NormalizeQobuzQualityCode(qualityCode),
               StringComparison.OrdinalIgnoreCase)
           && !string.IsNullOrWhiteSpace(resolution.DownloadUrl);

    private sealed record ProviderDownloadAttempt(bool Succeeded, Exception? Failure);

    private async Task<ProviderDownloadAttempt> TryDownloadWithProviderAsync(
        ProviderCandidate provider,
        long trackId,
        string qualityCode,
        QobuzDownloadRequest request,
        string outputPath,
        CancellationToken cancellationToken)
    {
        if (await _publicProviderRegistry.IsCoolingDownAsync(provider.Id, cancellationToken))
        {
            return new ProviderDownloadAttempt(
                false,
                await CreateCooldownFailureAsync(provider, cancellationToken));
        }

        var resolution = await TryResolveProviderAsync(provider, trackId, qualityCode, cancellationToken);
        if (resolution.Resolution == null)
        {
            return new ProviderDownloadAttempt(false, resolution.Failure);
        }

        try
        {
            request.Quality = qualityCode;
            await NotifySelectedQualityAsync(request, qualityCode);
            await ExecuteDownloadAndTagAsync(new DownloadExecutionContext
            {
                DownloadUrl = resolution.Resolution.DownloadUrl,
                OutputPath = outputPath,
                Request = request
            }, cancellationToken);
            return new ProviderDownloadAttempt(true, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RecordZarzFailureAsync(provider.Id, ex, 0, CancellationToken.None);
            if (!IsProviderStreamFailure(ex))
            {
                throw;
            }

            _logger.LogWarning(
                ex,
                "Qobuz provider {Provider} stream failed for track {TrackId} quality {Quality}; trying next provider.",
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(provider.Name),
                trackId,
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(qualityCode));
            return new ProviderDownloadAttempt(false, ex);
        }
    }

    private static bool IsProviderStreamFailure(Exception ex)
    {
        if (ex is HttpRequestException)
        {
            return true;
        }

        if (ex is InvalidOperationException invalidOperation)
        {
            return ExceptionMessageContainsAny(
                invalidOperation,
                "Qobuz download failed",
                "duration",
                "identity validation failed",
                "output file is missing");
        }

        return false;
    }

    private static string NormalizeQobuzQualityCode(string? quality) => QobuzQualityCodeNormalizer.Normalize(quality, defaultCode: "6");

    private sealed record ProviderResolutionAttempt(QobuzQualityResolution? Resolution, Exception? Failure);

    private async Task<ProviderResolutionAttempt> TryResolveProviderAsync(
        ProviderCandidate provider,
        long trackId,
        string qualityCode,
        CancellationToken cancellationToken)
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        await ProviderResolutionGate.WaitAsync(cancellationToken);
        try
        {
            var resolved = await provider.ResolveAsync(cancellationToken);
            stopwatch.Stop();
            if (resolved != null && !string.IsNullOrWhiteSpace(resolved.DownloadUrl))
            {
                await _publicProviderRegistry.RecordSuccessAsync(provider.Id, stopwatch.ElapsedMilliseconds, cancellationToken);
            }
            else
            {
                await _publicProviderRegistry.RecordFailureAsync(provider.Id, "empty_response", stopwatch.ElapsedMilliseconds, null, cancellationToken);
            }
            return new ProviderResolutionAttempt(resolved, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            await RecordZarzFailureAsync(provider.Id, ex, stopwatch.ElapsedMilliseconds, CancellationToken.None);

            _logger.LogWarning(
                ex,
                "Qobuz provider {Provider} canceled/timed out for track {TrackId} quality {Quality}",
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(provider.Name),
                trackId,
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(qualityCode));
            return new ProviderResolutionAttempt(null, ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await RecordZarzFailureAsync(provider.Id, ex, stopwatch.ElapsedMilliseconds, CancellationToken.None);

            _logger.LogWarning(
                ex,
                "Qobuz provider {Provider} failed for track {TrackId} quality {Quality}",
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(provider.Name),
                trackId,
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(qualityCode));
            return new ProviderResolutionAttempt(null, ex);
        }
        finally
        {
            ProviderResolutionGate.Release();
        }
    }


    private async Task<ProviderCandidate[]> BuildPublicProvidersAsync(long trackId, string qualityCode, CancellationToken cancellationToken)
    {
        var providers = new List<ProviderCandidate>();
        foreach (var provider in await _publicProviderRegistry.GetProvidersAsync(cancellationToken))
        {
            if (!provider.Enabled)
            {
                continue;
            }

            providers.Add(provider.Kind switch
            {
                "zarz-v2" => new ProviderCandidate(
                    provider.Id,
                    provider.DisplayName,
                    provider.CooldownUntil,
                    ct => TryGetSignedZarzStreamUrlAsync(trackId, qualityCode, ct)),
                _ => throw new InvalidOperationException($"Unsupported Qobuz provider kind '{provider.Kind}'.")
            });
        }
        return providers.ToArray();
    }

    private sealed record ProviderCandidate(
        string Id,
        string Name,
        DateTimeOffset? CooldownUntil,
        Func<CancellationToken, Task<QobuzQualityResolution?>> ResolveAsync);

    /// <summary>
    /// Builds the local-cooldown failure for a provider that was filtered out before any request.
    /// The candidate snapshot carries the persisted deadline; if it is missing or stale, the
    /// authoritative registry record is re-read. Only an actual persisted deadline becomes a
    /// structured deferral; no deadline is synthesized here.
    /// </summary>
    private async Task<InvalidOperationException> CreateCooldownFailureAsync(
        ProviderCandidate provider,
        CancellationToken cancellationToken)
    {
        var failure = new InvalidOperationException(
            $"Qobuz provider {provider.Name} is cooling down after a recent provider failure.");
        DateTimeOffset? cooldownUntil = provider.CooldownUntil is { } candidateUntil && candidateUntil > DateTimeOffset.UtcNow
            ? candidateUntil
            : null;
        if (cooldownUntil is null)
        {
            var current = (await _publicProviderRegistry.GetProvidersAsync(cancellationToken))
                .FirstOrDefault(candidate => string.Equals(candidate.Id, provider.Id, StringComparison.OrdinalIgnoreCase));
            if (current?.CooldownUntil is { } currentUntil && currentUntil > DateTimeOffset.UtcNow)
            {
                cooldownUntil = currentUntil;
            }
        }

        if (cooldownUntil is { } until)
        {
            FallbackFailureClassifier.AttachProviderDeferral(failure, until);
        }
        return failure;
    }

    private static bool ExceptionMessageContainsAny(Exception exception, params string[] fragments)
    {
        var message = exception.Message;
        return fragments.Any(fragment => message.Contains(fragment, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<QobuzQualityResolution?> TryGetSignedZarzStreamUrlAsync(
        long trackId,
        string qualityCode,
        CancellationToken cancellationToken)
    {
        var trackUrl = $"https://open.qobuz.com/track/{trackId}";
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            quality = MapZarzQuality(qualityCode),
            upload_to_r2 = false,
            id = trackId.ToString(CultureInfo.InvariantCulture),
            type = "track",
            url = trackUrl
        });
        using var response = await ZarzSignedSessionContract.SendTicketedDownloadAsync(
            token => _zarz.RequestTicketAsync(trackUrl, token),
            (ticket, token) => _zarz.SendSignedRequestAsync(
                HttpMethod.Post, ZarzDownloadPath, payload,
                new Dictionary<string, string> { ["X-Zarz-Ticket"] = ticket }, token),
            cancellationToken);
        var body = await ReadProviderResponseBodyAsync(response, "zarz", cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(ZarzSessionClient.BuildFailure("zarz", response, body));
        }

        if (TryExtractQualityResolution(
                body,
                "zarz",
                trackId,
                NormalizeQobuzQualityCode(qualityCode),
                "zarz",
                out var resolution))
        {
            return resolution;
        }

        throw new InvalidOperationException("Qobuz API v1.1.0 did not return a usable stream URL.");
    }

    public Task<ZarzSessionStatus> GetPublicDownloadSessionStatusAsync(CancellationToken cancellationToken)
        => _zarz.GetStatusAsync(cancellationToken);

    public Task<bool> HasPublicDownloadSessionAsync(CancellationToken cancellationToken)
        => _zarz.HasUsableSessionAsync(cancellationToken);

    public Task<bool> PeekPublicDownloadSessionAsync(CancellationToken cancellationToken)
        => _zarz.PeekUsableSessionAsync(cancellationToken);

    public Task<bool> RefreshPublicDownloadSessionIfDueAsync(CancellationToken cancellationToken)
        => _zarz.RefreshSessionIfDueAsync(cancellationToken);

    public Task<string?> BeginPublicDownloadVerificationAsync(
        CancellationToken cancellationToken,
        string? publicAppBaseUrl = null)
        => _zarz.BeginVerificationAsync(cancellationToken, publicAppBaseUrl);

    public Task CompletePublicDownloadVerificationAsync(string grant, CancellationToken cancellationToken)
        => _zarz.CompleteVerificationAsync(grant, cancellationToken);

    /// <summary>
    /// Single provider-health decision for every Zarz failure. Recording absence or verification
    /// evidence here would turn a per-recording answer into a provider-wide outage.
    /// </summary>
    private async Task RecordZarzFailureAsync(
        string providerId, Exception exception, long responseTimeMs, CancellationToken cancellationToken)
    {
        var decision = ZarzSignedSessionContract.ClassifyProviderFailure(exception, DateTimeOffset.UtcNow);
        if (decision.HealthCategory is null)
        {
            return;
        }
        await _publicProviderRegistry.RecordFailureAsync(
            providerId, decision.FailureClass, responseTimeMs, decision.RetryAtUtc, cancellationToken);
    }

    private static string MapZarzQuality(string qualityCode)
    {
        return NormalizeQobuzQualityCode(qualityCode) switch
        {
            "27" => "hi-res-max",
            "7" => "hi-res",
            _ => "cd"
        };
    }

    private static async Task<string> ReadProviderResponseBodyAsync(
        HttpResponseMessage response,
        string providerLabel,
        CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(body))
        {
            throw new InvalidOperationException($"{providerLabel} returned an empty response.");
        }

        return body;
    }

    private static bool TryExtractQualityResolution(
        string body,
        string providerLabel,
        long trackId,
        string qualityCode,
        string provider,
        out QobuzQualityResolution? resolution)
    {
        resolution = null;
        string? directUrl;
        if (TryExtractDirectUrlPayload(body, out directUrl))
        {
            resolution = new QobuzQualityResolution(
                trackId,
                qualityCode,
                string.Empty,
                directUrl!,
                0,
                0,
                provider);
            return true;
        }

        if (LooksLikeHtml(body))
        {
            throw new InvalidOperationException($"{providerLabel} returned HTML instead of JSON.");
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (TryExtractProviderUrl(doc.RootElement, out directUrl))
            {
                var qualityElement = ResolveProviderPayloadElement(doc.RootElement);
                var bitDepth = ReadProviderNumber(qualityElement, "bit_depth");
                var samplingRate = ReadProviderNumber(qualityElement, "sampling_rate");
                var availableQuality = ReadProviderString(qualityElement, "quality_label");
                resolution = new QobuzQualityResolution(
                    trackId,
                    qualityCode,
                    QobuzQualityCodeNormalizer.Normalize(availableQuality, defaultCode: string.Empty),
                    directUrl!,
                    bitDepth > 0 ? (int)Math.Round(bitDepth) : 0,
                    NormalizeProviderSamplingRate(samplingRate),
                    provider);
                return true;
            }
        }
        catch (JsonException)
        {
            throw new InvalidOperationException($"{providerLabel} response was not valid JSON.");
        }

        return false;
    }

    private static JsonElement ResolveProviderPayloadElement(JsonElement root)
        => root.ValueKind == JsonValueKind.Object
           && root.TryGetProperty("data", out var data)
           && data.ValueKind == JsonValueKind.Object
            ? data
            : root;

    private static double ReadProviderNumber(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(propertyName, out var value))
        {
            return 0;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number))
        {
            return number;
        }

        return value.ValueKind == JsonValueKind.String
               && double.TryParse(
                   value.GetString(),
                   NumberStyles.Float,
                   CultureInfo.InvariantCulture,
                   out number)
            ? number
            : 0;
    }

    private static string ReadProviderString(JsonElement element, string propertyName)
        => element.ValueKind == JsonValueKind.Object
           && element.TryGetProperty(propertyName, out var value)
           && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim() ?? string.Empty
            : string.Empty;

    private static double NormalizeProviderSamplingRate(double samplingRate)
        => samplingRate >= 1000 ? samplingRate / 1000d : samplingRate;

    private static bool TryExtractProviderUrl(JsonElement root, out string? url)
    {
        url = null;

        if (root.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (TryReadProviderUrl(root, out url))
        {
            return true;
        }

        if (root.TryGetProperty("data", out var dataProp) && dataProp.ValueKind == JsonValueKind.Object)
        {
            return TryReadProviderUrl(dataProp, out url);
        }

        return false;
    }

    private static bool TryReadProviderUrl(JsonElement element, out string? url)
    {
        url = ProviderUrlPropertyNames
            .Select(propertyName => element.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.String
                ? property.GetString()
                : null)
            .FirstOrDefault(static providerUrl => !string.IsNullOrWhiteSpace(providerUrl));

        return !string.IsNullOrWhiteSpace(url);
    }

    private Task DownloadFileAsync(string url, string outputPath, Func<double, double, Task>? progressCallback,
        CancellationToken cancellationToken, Action? onFirstByte = null)
        => DownloadStreamHelper.DownloadFileAsync(_downloadClient, url, outputPath,
            progressCallback, cancellationToken, onFirstByte: onFirstByte);

    private static async Task EnsureFinalDestinationAllowedAsync(
        QobuzDownloadRequest request,
        string outputPath,
        CancellationToken cancellationToken)
    {
        var decision = await DownloadDedupeService.CheckFinalDestinationAsync(
            DownloadDedupeService.FromEngineDownloadRequest(request, outputPath),
            cancellationToken);
        if (!decision.Allowed)
        {
            throw new QobuzExistingFinalDestinationException(
                outputPath,
                decision.Message ?? "Qobuz final destination rejected by dedupe.");
        }
    }

    private async Task ExecuteDownloadAndTagAsync(
        DownloadExecutionContext context,
        CancellationToken cancellationToken)
    {
        var stagingPath = DownloadFileUtilities.BuildFormatPreservingStagingPath(context.OutputPath);
        DownloadFileUtilities.TryDeleteFile(stagingPath);
        try
        {
            var audioWait = System.Diagnostics.Stopwatch.StartNew();
            var firstByteObserved = false;
            try
            {
                await DownloadFileAsync(
                    context.DownloadUrl,
                    stagingPath,
                    context.Request.ProgressCallback,
                    cancellationToken,
                    () =>
                    {
                        if (firstByteObserved) return;
                        firstByteObserved = true;
                        _logger.LogInformation("Qobuz acquisition audio-first-byte elapsedMs={ElapsedMs}",
                            audioWait.ElapsedMilliseconds);
                    });
            }
            finally
            {
                if (!firstByteObserved)
                {
                    // A cancelled transfer is expected to end without audio; only warn when the
                    // transfer finished (or failed) without ever producing a byte.
                    if (cancellationToken.IsCancellationRequested)
                    {
                        _logger.LogDebug("Qobuz acquisition audio-first-byte canceled elapsedMs={ElapsedMs}",
                            audioWait.ElapsedMilliseconds);
                    }
                    else
                    {
                        _logger.LogWarning("Qobuz acquisition audio-first-byte missing elapsedMs={ElapsedMs}",
                            audioWait.ElapsedMilliseconds);
                    }
                }
            }

            var durationValidation = AudioDurationGuard.ValidateAgainstPreview(
                stagingPath,
                context.Request.DurationSeconds);
            if (!durationValidation.Success)
            {
                throw new InvalidOperationException(durationValidation.Message);
            }
            if (!durationValidation.Conclusive && _logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Qobuz duration validation was inconclusive for {Output}: {Reason}", context.OutputPath, durationValidation.Message);
            }

            var identityValidation = ValidateDownloadedAudioIdentity(
                stagingPath,
                context.Request);
            if (!identityValidation.Success)
            {
                throw new InvalidOperationException(identityValidation.Message);
            }
            if (!identityValidation.Conclusive && _logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Qobuz identity validation was inconclusive for {Output}: {Reason}", context.OutputPath, identityValidation.Message);
            }

            IOFile.Move(stagingPath, context.OutputPath, overwrite: false);
        }
        catch
        {
            DownloadFileUtilities.TryDeleteFile(stagingPath);
            throw;
        }
    }

    private sealed class DownloadExecutionContext
    {
        public required string DownloadUrl { get; init; }
        public required string OutputPath { get; init; }
        public required QobuzDownloadRequest Request { get; init; }
    }

    private static AudioIdentityGuardResult ValidateDownloadedAudioIdentity(
        string filePath,
        QobuzDownloadRequest request)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !IOFile.Exists(filePath))
        {
            return AudioIdentityGuardResult.Fail("Audio identity validation failed: output file is missing.");
        }

        try
        {
            using var tagFile = TagLib.File.Create(filePath);
            var mismatches = new List<string>();
            var comparedFields = 0;
            var expectedIsrc = request.Isrc?.Trim();
            var actualIsrc = tagFile.Tag.ISRC?.Trim();
            if (!string.IsNullOrWhiteSpace(expectedIsrc)
                && !string.IsNullOrWhiteSpace(actualIsrc)
                && !string.Equals(actualIsrc, expectedIsrc, StringComparison.OrdinalIgnoreCase))
            {
                return AudioIdentityGuardResult.Fail(
                    $"Audio identity validation failed: ISRC (expected {expectedIsrc}, got {actualIsrc}).");
            }

            if (!string.IsNullOrWhiteSpace(expectedIsrc) && !string.IsNullOrWhiteSpace(actualIsrc)) comparedFields++;

            if (CompareIdentityField(request.TrackName, tagFile.Tag.Title, QobuzTitlesMatch, "title", mismatches))
            {
                comparedFields++;
            }

            var actualArtist = FirstNonEmpty(
                tagFile.Tag.FirstPerformer?.Trim(),
                tagFile.Tag.FirstAlbumArtist?.Trim());
            if (CompareIdentityField(request.ArtistName, actualArtist, QobuzArtistsMatch, "artist", mismatches))
            {
                comparedFields++;
            }

            if (mismatches.Count >= 2)
            {
                return AudioIdentityGuardResult.Fail($"Audio identity validation failed: {string.Join("; ", mismatches)}.");
            }
            if (mismatches.Count == 1)
            {
                return AudioIdentityGuardResult.Inconclusive($"One embedded identity field disagreed: {mismatches[0]}.");
            }
            return comparedFields == 0
                ? AudioIdentityGuardResult.Inconclusive("No embedded recording identity was available to compare.")
                : AudioIdentityGuardResult.Ok();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return AudioIdentityGuardResult.Inconclusive($"Embedded identity could not be read: {ex.Message}");
        }
    }

    private static bool CompareIdentityField(
        string? expected,
        string? actual,
        Func<string, string, bool> matches,
        string fieldName,
        List<string> mismatches)
    {
        expected = expected?.Trim();
        actual = actual?.Trim();
        if (string.IsNullOrWhiteSpace(expected) || string.IsNullOrWhiteSpace(actual))
        {
            return false;
        }

        if (!matches(expected, actual))
        {
            mismatches.Add($"{fieldName} (expected '{expected}', got '{actual}')");
        }

        return true;
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value));
    }

    private sealed record AudioIdentityGuardResult(bool Success, bool Conclusive, string Message)
    {
        public static AudioIdentityGuardResult Ok() => new(true, true, string.Empty);
        public static AudioIdentityGuardResult Inconclusive(string message) => new(true, false, message);
        public static AudioIdentityGuardResult Fail(string message) => new(false, true, message);
    }

    private static bool QobuzArtistsMatch(string expectedArtist, string foundArtist)
    {
        return TrackTitleMatcher.ArtistsMatch(expectedArtist, foundArtist)
            || IsCrossScriptVariant(expectedArtist, foundArtist);
    }

    private static bool IsCrossScriptVariant(string expectedArtist, string foundArtist)
    {
        return IsLatinScript(expectedArtist) != IsLatinScript(foundArtist);
    }

    private static bool QobuzTitlesMatch(string expectedTitle, string foundTitle)
    {
        if (TrackTitleMatcher.HasVersionDrift(expectedTitle, foundTitle))
        {
            return false;
        }

        var normExpected = NormalizeText(expectedTitle);
        var normFound = NormalizeText(foundTitle);
        if (string.IsNullOrWhiteSpace(normExpected) || string.IsNullOrWhiteSpace(normFound))
        {
            return false;
        }

        if (normExpected == normFound)
        {
            return true;
        }

        if (normExpected.Contains(normFound) || normFound.Contains(normExpected))
        {
            return true;
        }

        var cleanExpected = CleanTitle(normExpected);
        var cleanFound = CleanTitle(normFound);
        if (!string.IsNullOrWhiteSpace(cleanExpected) && cleanExpected == cleanFound)
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(cleanExpected) && !string.IsNullOrWhiteSpace(cleanFound) &&
            (cleanExpected.Contains(cleanFound) || cleanFound.Contains(cleanExpected)))
        {
            return true;
        }

        var coreExpected = QobuzTitleHelpers.ExtractCoreTitle(normExpected);
        var coreFound = QobuzTitleHelpers.ExtractCoreTitle(normFound);
        if (!string.IsNullOrWhiteSpace(coreExpected) && coreExpected == coreFound)
        {
            return true;
        }

        if (IsLatinScript(expectedTitle) != IsLatinScript(foundTitle))
        {
            return true;
        }

        return false;
    }

    private static string NormalizeText(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var normalized = value.Trim().ToLowerInvariant();
        normalized = Regex.Replace(normalized, @"\s+", " ", RegexOptions.None, RegexTimeout);
        return normalized;
    }

    private static string CleanTitle(string title)
    {
        var cleaned = title;
        var versionPatterns = new[]
        {
            "remaster", "remastered", "deluxe", "bonus", "single",
            "album version", "radio edit", "original mix", "extended",
            "club mix", "remix", "live", "acoustic", "demo"
        };

        while (true)
        {
            var startParen = cleaned.LastIndexOf('(');
            var endParen = cleaned.LastIndexOf(')');
            if (startParen >= 0 && endParen > startParen)
            {
                var content = cleaned[(startParen + 1)..endParen].ToLowerInvariant();
                if (versionPatterns.Any(pattern => content.Contains(pattern)))
                {
                    cleaned = $"{cleaned[..startParen].Trim()} {cleaned[(endParen + 1)..].Trim()}".Trim();
                    continue;
                }
            }
            break;
        }

        while (true)
        {
            var startBracket = cleaned.LastIndexOf('[');
            var endBracket = cleaned.LastIndexOf(']');
            if (startBracket >= 0 && endBracket > startBracket)
            {
                var content = cleaned[(startBracket + 1)..endBracket].ToLowerInvariant();
                if (versionPatterns.Any(pattern => content.Contains(pattern)))
                {
                    cleaned = $"{cleaned[..startBracket].Trim()} {cleaned[(endBracket + 1)..].Trim()}".Trim();
                    continue;
                }
            }
            break;
        }

        var dashPatterns = new[]
        {
            " - remaster", " - remastered", " - single version", " - radio edit",
            " - live", " - acoustic", " - demo", " - remix"
        };
        var matchedSuffix = dashPatterns.FirstOrDefault(pattern => cleaned.EndsWith(pattern, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrEmpty(matchedSuffix))
        {
            cleaned = cleaned[..^matchedSuffix.Length];
        }

        cleaned = Regex.Replace(cleaned, @"\s+", " ", RegexOptions.None, RegexTimeout);
        return cleaned.Trim();
    }

    private static bool IsLatinScript(string value)
    {
        foreach (var code in value.EnumerateRunes().Select(rune => rune.Value))
        {
            if (code < 0x80)
            {
                continue;
            }

            if (IsLatinExtendedCodePoint(code))
            {
                continue;
            }

            if (IsKnownNonLatinScriptCodePoint(code))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsLatinExtendedCodePoint(int code)
    {
        return IsInAnyRange(code, ExtendedLatinRanges);
    }

    private static bool IsKnownNonLatinScriptCodePoint(int code)
    {
        return IsInAnyRange(code, NonLatinScriptRanges);
    }

    private static bool IsInAnyRange(int code, (int Start, int End)[] ranges)
    {
        foreach (var (start, end) in ranges)
        {
            if (code >= start && code <= end)
            {
                return true;
            }
        }

        return false;
    }

    private static bool LooksLikeHtml(string value)
    {
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch))
            {
                continue;
            }

            return ch == '<';
        }

        return false;
    }

    private static bool TryExtractDirectUrlPayload(string value, out string? url)
    {
        url = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
        {
            trimmed = trimmed[1..^1];
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        url = trimmed;
        return true;
    }

}

internal sealed class QobuzExistingFinalDestinationException : InvalidOperationException
{
    public QobuzExistingFinalDestinationException(string filePath, string message)
        : base(message)
    {
        FilePath = filePath;
    }

    public string FilePath { get; }
}
