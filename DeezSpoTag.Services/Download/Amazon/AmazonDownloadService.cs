using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.Cryptography;
using System.Text;
using System.Globalization;
using System.Linq;
using IOFile = System.IO.File;
using DeezSpoTag.Services.Download;
using Microsoft.Extensions.Logging;
using DeezSpoTag.Services.Download.Utils;
using System.Diagnostics;
using DeezSpoTag.Integrations.Amazon;
using DeezSpoTag.Services.Download.Shared.Utils;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Utils;

namespace DeezSpoTag.Services.Download.Amazon;

public sealed class AmazonDownloadService : IAmazonDownloadService
{
    private static readonly string ZarzBaseUrl = new UriBuilder(Uri.UriSchemeHttps, "api.zarz.moe")
    {
        Path = "v2"
    }.Uri.AbsoluteUri;
    private const string ZarzDownloadPath = "/dl/amazeamazeamaze";
    private const string ZarzAppVersion = "amzn@2.3.12";
    private const string FlacExtension = ".flac";
    private const string ErrorLogLevel = "error";
    private const string TransientFailureCategory = "transient";
    private const string TimeoutFailureCategory = "timeout";
    private const string EmptyResponseFailureCategory = "empty_response";
    private static readonly string[] FfmpegExecutableNamesWindows = ["ffmpeg.exe", "ffmpeg"];
    private static readonly string[] FfmpegExecutableNamesUnix = ["ffmpeg"];
    private static readonly string[] FfprobeExecutableNamesWindows = ["ffprobe.exe", "ffprobe"];
    private static readonly string[] FfprobeExecutableNamesUnix = ["ffprobe"];
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    ///     Amazon's own source id, taken from the canonical definition rather than spelled out.
    /// </summary>
    /// <remarks>
    ///     Every call below hands this to the shared Zarz session coordinator, which keys its
    ///     session record and its verification grant by source id. A copy of this literal that
    ///     drifted would store the session under a key nothing reads back, and every request would
    ///     look like it had no session.
    /// </remarks>
    private const string AmazonSource = DownloadTagSourceHelper.AmazonSource;

    private readonly ILogger<AmazonDownloadService> _logger;
    private readonly IAmazonPublicProviderRegistry _publicProviderRegistry;
    private readonly HttpClient _client;
    private readonly IAmazonFallbackTrackResolver? _catalogResolver;
    private readonly ZarzSessionClient _zarz;
    public AmazonDownloadService(
        ILogger<AmazonDownloadService> logger,
        IAmazonPublicProviderRegistry publicProviderRegistry,
        ZarzSignedSessionCoordinator zarzSessions,
        IAmazonFallbackTrackResolver? catalogResolver = null,
        Func<ZarzSessionClientOptions>? zarzOptionsResolver = null)
    {
        _logger = logger;
        _publicProviderRegistry = publicProviderRegistry;
        _catalogResolver = catalogResolver;
        _client = new HttpClient
        {
            Timeout = TimeSpan.FromMinutes(2)
        };
        _zarz = new ZarzSessionClient(
            new ZarzSessionClientOptions(
                AmazonSource, "Amazon", ZarzAppVersion, ZarzBaseUrl, ZarzDownloadPath, "amazeamazeamaze",
                ZarzSignedSessionContract.BuildBootstrapQuery,
                ZarzSignedSessionContract.ResolveVerificationUrl,
                ZarzSignedSessionContract.ExchangeGrantAsync,
                ZarzSignedSessionContract.RefreshPath),
            () => _client, zarzSessions, zarzOptionsResolver,
            (stage, elapsedMs, succeeded) => _logger.LogInformation(
                "Amazon acquisition {Stage} elapsedMs={ElapsedMs} succeeded={Succeeded}",
                stage, elapsedMs, succeeded));
    }

    public async Task<string> DownloadAsync(
        AmazonDownloadRequest request,
        bool embedMaxQualityCover,
        DeezSpoTag.Core.Models.Settings.TagSettings? tagSettings,
        Func<double, double, Task>? progressCallback,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(request.OutputDir);

        // A saved (matrix) Amazon ID on the request is authoritative for this audio
        // step and outranks a differing service URL. The URL is used only when the
        // request carries no saved ID.
        var savedAmazonId = EngineLinkParser.NormalizeAmazonTrackId(request.AmazonId);
        string? amazonUrl;
        if (!string.IsNullOrWhiteSpace(savedAmazonId))
        {
            amazonUrl = $"https://music.amazon.com/tracks/{Uri.EscapeDataString(savedAmazonId)}";
        }
        else
        {
            amazonUrl = EngineLinkParser.TryNormalizeAmazonUrl(request.ServiceUrl);
            if (string.IsNullOrWhiteSpace(amazonUrl))
            {
                throw new InvalidOperationException("Amazon download requires a valid Amazon ID or service URL.");
            }
        }

        if (string.IsNullOrWhiteSpace(amazonUrl))
        {
            throw new InvalidOperationException("Amazon Music URL not available");
        }

        var expectedPathContext = new AudioFilePathHelper.AudioPathContext
        {
            OutputDir = request.OutputDir,
            Title = request.TrackName,
            Artist = request.ArtistName,
            Album = request.AlbumName,
            AlbumArtist = request.AlbumArtist,
            ReleaseDate = request.ReleaseDate,
            TrackNumber = request.SpotifyTrackNumber,
            DiscNumber = request.SpotifyDiscNumber,
            FilenameFormat = request.FilenameFormat,
            IncludeTrackNumber = request.IncludeTrackNumber,
            Position = request.Position,
            UseAlbumTrackNumber = false,
            Sanitize = value => DownloadFileUtilities.SanitizeFilename(value, "Unknown")
        };
        var expectedPaths = AudioFilePathHelper.BuildExpectedPaths(expectedPathContext, FlacExtension, ".m4a");
        await EnsureExpectedFinalDestinationsAllowedAsync(request, expectedPaths, cancellationToken);

        var filePath = await DownloadFromServiceAsync(amazonUrl, request.Quality, request.OutputDir, progressCallback, cancellationToken, request);
        var durationValidation = AudioDurationGuard.ValidateAgainstPreview(filePath, request.DurationSeconds);
        if (!durationValidation.Success)
        {
            DownloadFileUtilities.TryDeleteFile(filePath);
            throw new InvalidOperationException(durationValidation.Message);
        }

        ValidateAcquiredAudio(request, filePath);

        var renamedPath = await TryRenameAndTagAsync(
            new RenameAndTagRequest(
                FilePath: filePath,
                OutputDir: request.OutputDir,
                FilenameFormat: request.FilenameFormat,
                IncludeTrackNumber: request.IncludeTrackNumber,
                Position: request.Position,
                TrackTitle: request.TrackName,
                ArtistName: request.ArtistName,
                AlbumTitle: request.AlbumName,
                AlbumArtist: request.AlbumArtist,
                ReleaseDate: request.ReleaseDate,
                CoverUrl: request.CoverUrl,
                Isrc: request.Isrc,
                SpotifyTrackNumber: request.SpotifyTrackNumber,
                SpotifyDiscNumber: request.SpotifyDiscNumber,
                SpotifyTotalTracks: request.SpotifyTotalTracks,
                EmbedMaxQualityCover: embedMaxQualityCover,
                TagSettings: tagSettings,
                RequestedLocalQualityRank: request.RequestedLocalQualityRank));

        return renamedPath ?? filePath;
    }

    private static void ValidateAcquiredAudio(AmazonDownloadRequest request, string filePath)
    {
        // Validate the temporary acquisition before it can replace a library file.
        // Ultra HD needs positive 24-bit evidence, rather than unavailable catalog preflight.
        var result = DeliveredAudioQualityGuard.Validate(
            new AmazonQueueItem { Quality = request.Quality }, filePath);
        var unverifiedUltraHd = string.Equals(request.Quality?.Trim(), "ULTRA_HD_FLAC", StringComparison.OrdinalIgnoreCase)
            && !result.Conclusive;
        if (!result.Success || unverifiedUltraHd)
        {
            DownloadFileUtilities.TryDeleteFile(filePath);
            throw new DeliveredAudioQualityBelowPlanStepException(unverifiedUltraHd
                ? "Amazon Ultra HD FLAC requires verified 24-bit audio; the downloaded file could not be inspected."
                : result.Message);
        }
    }

    private async Task<string> DownloadFromServiceAsync(
        string amazonUrl,
        string quality,
        string outputDir,
        Func<double, double, Task>? progressCallback,
        CancellationToken cancellationToken,
        AmazonDownloadRequest? recording = null)
    {
        var asin = ExtractAmazonAsin(amazonUrl);
        if (string.IsNullOrWhiteSpace(asin))
        {
            throw new InvalidOperationException("Amazon download requires a valid Amazon ASIN.");
        }

        // An ASIN carried on the request is the saved (matrix) identity for this audio
        // step: a 404 for it must not be repaired by substituting a different ASIN.
        // Recovery below stays available only when the ASIN came from the service URL
        // alone, with no saved ID on the request.
        var savedAsin = EngineLinkParser.NormalizeAmazonTrackId(recording?.AmazonId);
        var preserveRequestedAsin = !string.IsNullOrWhiteSpace(savedAsin)
            && string.Equals(savedAsin, asin, StringComparison.OrdinalIgnoreCase);
        var state = new AmazonAcquisitionState(
            asin,
            ResolveAmazonCodec(quality),
            quality,
            outputDir,
            progressCallback,
            recording,
            cancellationToken,
            preserveRequestedAsin);
        var providers = (await _publicProviderRegistry.GetProvidersAsync(cancellationToken))
            .Where(static provider => provider.Enabled)
            .ToArray();
        if (providers.Length == 0)
        {
            throw new InvalidOperationException("No enabled Amazon public download API provider.");
        }

        Exception? lastError = null;
        foreach (var provider in providers)
        {
            var stopwatch = Stopwatch.StartNew();
            using var resolutionDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            resolutionDeadline.CancelAfter(TimeSpan.FromSeconds(60));
            var attempt = await TryDownloadFromProviderAsync(
                    state, provider, stopwatch, resolutionDeadline)
                .ConfigureAwait(false);
            if (attempt.Succeeded)
            {
                return attempt.Path;
            }

            lastError = attempt.Failure;
        }

        throw lastError ?? new InvalidOperationException("Amazon download URL not available.");
    }

    private async Task<AmazonProviderDownloadResult> TryDownloadFromProviderAsync(
        AmazonAcquisitionState state,
        AmazonPublicProvider provider,
        Stopwatch stopwatch,
        CancellationTokenSource resolutionDeadline)
    {
        var providerId = provider.Id;
        var cooldownUntil = provider.CooldownUntil is { } candidateUntil && candidateUntil > DateTimeOffset.UtcNow
            ? candidateUntil
            : (DateTimeOffset?)null;
        var isCoolingDown = cooldownUntil is not null
            || await _publicProviderRegistry.IsCoolingDownAsync(providerId, state.CancellationToken).ConfigureAwait(false);
        if (cooldownUntil is null && isCoolingDown)
        {
            var current = (await _publicProviderRegistry.GetProvidersAsync(state.CancellationToken).ConfigureAwait(false))
                .FirstOrDefault(candidate => string.Equals(candidate.Id, providerId, StringComparison.OrdinalIgnoreCase));
            cooldownUntil = current?.CooldownUntil is { } currentUntil && currentUntil > DateTimeOffset.UtcNow
                ? currentUntil
                : null;
        }

        if (cooldownUntil is { } until)
        {
            var failure = new InvalidOperationException(
                "Amazon provider is cooling down until its advertised retry time.");
            FallbackFailureClassifier.AttachProviderDeferral(failure, until);
            return new AmazonProviderDownloadResult(false, string.Empty, failure, state.Asin);
        }

        if (isCoolingDown)
        {
            return new AmazonProviderDownloadResult(
                false, string.Empty,
                new InvalidOperationException("Amazon provider is cooling down until its advertised retry time."),
                state.Asin);
        }

        try
        {
            return await DownloadFromProviderAsync(state, providerId, stopwatch, resolutionDeadline)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (resolutionDeadline.Token.IsCancellationRequested
            && !state.CancellationToken.IsCancellationRequested)
        {
            stopwatch.Stop();
            var timeoutFailure = new TimeoutException("Amazon stream resolution timed out.", ex);
            await RecordProviderFailureAsync(
                    providerId, TimeoutFailureCategory, stopwatch.ElapsedMilliseconds, state.CancellationToken, timeoutFailure)
                .ConfigureAwait(false);
            return new AmazonProviderDownloadResult(
                false, string.Empty, timeoutFailure, state.Asin);
        }
        catch (OperationCanceledException) when (state.CancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            stopwatch.Stop();
            LogProviderFailure(ex, providerId);
            await RecordProviderFailureAsync(
                    providerId, TransientFailureCategory, stopwatch.ElapsedMilliseconds, state.CancellationToken, ex)
                .ConfigureAwait(false);
            return new AmazonProviderDownloadResult(false, string.Empty, ex, state.Asin);
        }
        catch (JsonException ex)
        {
            stopwatch.Stop();
            LogProviderFailure(ex, providerId);
            await RecordProviderFailureAsync(
                    providerId, EmptyResponseFailureCategory, stopwatch.ElapsedMilliseconds, state.CancellationToken, ex)
                .ConfigureAwait(false);
            return new AmazonProviderDownloadResult(
                false, string.Empty, new InvalidOperationException("Amazon download API returned invalid media metadata.", ex), state.Asin);
        }
        catch (IOException ex)
        {
            stopwatch.Stop();
            LogProviderFailure(ex, providerId);
            await RecordProviderFailureAsync(
                    providerId, TransientFailureCategory, stopwatch.ElapsedMilliseconds, state.CancellationToken, ex)
                .ConfigureAwait(false);
            return new AmazonProviderDownloadResult(false, string.Empty, ex, state.Asin);
        }
        catch (InvalidOperationException ex)
        {
            stopwatch.Stop();
            LogProviderFailure(ex, providerId);
            await RecordProviderFailureAsync(
                    providerId, TransientFailureCategory, stopwatch.ElapsedMilliseconds, state.CancellationToken, ex)
                .ConfigureAwait(false);
            return new AmazonProviderDownloadResult(false, string.Empty, ex, state.Asin);
        }
    }

    private async Task<AmazonProviderDownloadResult> DownloadFromProviderAsync(
        AmazonAcquisitionState state,
        string providerId,
        Stopwatch stopwatch,
        CancellationTokenSource resolutionDeadline)
    {
        using var originalResponse = await SendZarzDownloadRequestAsync(
                state.Asin, state.Codec, resolutionDeadline.Token)
            .ConfigureAwait(false);
        var response = originalResponse;
        var body = await response.Content.ReadAsStringAsync(resolutionDeadline.Token).ConfigureAwait(false);
        LogAcquisitionTrace(state, response, body);

        if (!state.PreserveRequestedAsin
            && !state.CatalogChecked && state.Recording is not null && _catalogResolver is not null
            && ShouldRecoverCatalogAsinFrom404(response.StatusCode, body))
        {
            state.CatalogChecked = true;
            resolutionDeadline.Token.ThrowIfCancellationRequested();
            var canonical = await _catalogResolver.ResolveAmazonCanonicalTrackAsync(
                    state.Asin, state.Recording.TrackName, state.Recording.ArtistName, state.Recording.AlbumName,
                    state.Recording.DurationSeconds > 0 ? checked(state.Recording.DurationSeconds * 1000) : null,
                    state.Recording.Isrc, resolutionDeadline.Token)
                .ConfigureAwait(false);
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(
                    "Amazon canonical ASIN recovery: requested={Requested} resolved={Resolved}",
                    state.Asin, canonical?.Id ?? "(none)");
            }

            if (canonical is not null && ExtractAmazonAsin(canonical.Id) == canonical.Id
                && !string.Equals(canonical.Id, state.Asin, StringComparison.OrdinalIgnoreCase))
            {
                state.Asin = canonical.Id;
                using var renewed = await SendZarzDownloadRequestAsync(
                        state.Asin, state.Codec, resolutionDeadline.Token)
                    .ConfigureAwait(false);
                body = await renewed.Content.ReadAsStringAsync(resolutionDeadline.Token).ConfigureAwait(false);
                // Detach the small descriptor response from its request lifetime.
                response = new HttpResponseMessage(renewed.StatusCode) { Content = new StringContent(body) };
                foreach (var header in renewed.Headers)
                {
                    response.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            }
        }

        using var recoveredResponse = ReferenceEquals(response, originalResponse) ? null : response;
        resolutionDeadline.Token.ThrowIfCancellationRequested();
        // The resolution deadline covers descriptors and canonical-ID recovery, not the audio transfer.
        resolutionDeadline.CancelAfter(Timeout.InfiniteTimeSpan);
        stopwatch.Stop();
        if (!response.IsSuccessStatusCode)
        {
            DateTimeOffset? retryAtUtc = null;
            if (!IsTerminalTrackNotFound(response.StatusCode, body))
            {
                // A recording/tier answer is not a gateway outage: leave provider health alone.
                var decision = ZarzSignedSessionContract.ClassifyProviderFailure(
                    new HttpRequestException(
                        ZarzSessionClient.BuildFailure("Amazon download API", response, body),
                        null, response.StatusCode),
                    DateTimeOffset.UtcNow);
                retryAtUtc = decision.RetryAtUtc;
                if (decision.HealthCategory is not null)
                {
                    await _publicProviderRegistry.RecordFailureAsync(
                            providerId, decision.FailureClass, stopwatch.ElapsedMilliseconds,
                            decision.RetryAtUtc, state.CancellationToken)
                        .ConfigureAwait(false);
                }
            }
            var failure = new HttpRequestException(
                ZarzSessionClient.BuildFailure("Amazon download API", response, body), null, response.StatusCode);
            FallbackFailureClassifier.AttachProviderErrorContract(failure, body);
            FallbackFailureClassifier.AttachProviderRetryAfterUtc(failure, retryAtUtc);
            return new AmazonProviderDownloadResult(false, string.Empty, failure, state.Asin);
        }

        var media = DeserializeZarzMedia(body);
        if (string.IsNullOrWhiteSpace(media?.Audio?.Url))
        {
            await _publicProviderRegistry.RecordFailureAsync(
                    providerId, EmptyResponseFailureCategory, stopwatch.ElapsedMilliseconds, state.CancellationToken)
                .ConfigureAwait(false);
            return new AmazonProviderDownloadResult(
                false, string.Empty, new InvalidOperationException("Amazon download URL not available."), state.Asin);
        }

        await _publicProviderRegistry.RecordSuccessAsync(providerId, stopwatch.ElapsedMilliseconds, state.CancellationToken)
            .ConfigureAwait(false);
        var extension = ResolveAmazonExtension(state.Codec, media.Audio.Codec, media.Audio.Url);
        var encryptedPath = BuildAcquisitionPath(
            state.OutputDir, state.Asin, state.Codec, media.Audio.Key, extension, state.Recording);
        await DownloadFileAsync(
                media.Audio.Url, encryptedPath, state.ProgressCallback, state.CancellationToken)
            .ConfigureAwait(false);
        var path = string.IsNullOrWhiteSpace(media.Audio.Key)
            ? encryptedPath
            : await DecryptAmazonMediaAsync(encryptedPath, media.Audio.Key, state.OutputDir, state.CancellationToken)
                .ConfigureAwait(false);
        return new AmazonProviderDownloadResult(true, path, null, state.Asin);
    }

    private void LogAcquisitionTrace(
        AmazonAcquisitionState state,
        HttpResponseMessage response,
        string body)
    {
        if (!_logger.IsEnabled(LogLevel.Debug))
        {
            return;
        }

        // Sanitized acquisition trace: no ticket, token, header or media URL is logged.
        _logger.LogDebug(
            "Amazon acquisition trace: asin={Asin} codec={Codec} quality={Quality} path={Path} status={Status} body={Body}",
            state.Asin, state.Codec, string.IsNullOrWhiteSpace(state.Quality) ? "(default)" : state.Quality,
            ZarzDownloadPath, (int)response.StatusCode,
            DeezSpoTag.Core.Security.LogSanitizer.OneLine(body));
    }

    private void LogProviderFailure(Exception exception, string providerId)
    {
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug(exception, "Amazon public provider download failed for {ProviderId}.", providerId);
        }
    }

    private async Task RecordProviderFailureAsync(
        string providerId,
        string category,
        long elapsedMilliseconds,
        CancellationToken cancellationToken,
        Exception? failure = null)
    {
        DateTimeOffset? retryAtUtc = null;
        if (failure is not null)
        {
            var decision = ZarzSignedSessionContract.ClassifyProviderFailure(failure, DateTimeOffset.UtcNow);
            retryAtUtc = decision.RetryAtUtc;
            FallbackFailureClassifier.AttachProviderRetryAfterUtc(failure, retryAtUtc);
            if (decision.HealthCategory is null)
            {
                // Recording/authentication evidence (e.g. a bare 404 for a saved ASIN or
                // REQUEST_AUTH_INVALID) must not mutate provider health or create a
                // cooldown, matching the Qobuz/Deezer health helpers.
                return;
            }
        }

        await _publicProviderRegistry.RecordFailureAsync(
                providerId, category, elapsedMilliseconds, retryAtUtc, cancellationToken)
            .ConfigureAwait(false);
    }


    /// <summary>
    /// A 404 from the acquisition endpoint can mean the saved ASIN is stale for this market even
    /// when the provider gave no machine-readable absence contract. Ported from the upstream
    /// extension: perform ONE bounded canonical-ASIN lookup on any non-retryable, non-verification
    /// 404 and retry with a validated different ASIN if one is found. This is NOT an absence
    /// verdict — a contract-less 404 stays non-terminal — and it never searches for a different
    /// recording or changes the requested quality.
    /// </summary>
    internal static bool ShouldRecoverCatalogAsinFrom404(System.Net.HttpStatusCode status, string body)
    {
        if (status != System.Net.HttpStatusCode.NotFound) return false;
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
            var contract = ZarzSignedSessionCoordinator.ParseContract(body);
            if (contract.Retryable) return false;
            if (string.Equals(contract.Code, "VERIFY_REQUIRED", StringComparison.OrdinalIgnoreCase)
                || string.Equals(contract.Action, "verify", StringComparison.OrdinalIgnoreCase)) return false;
            return string.IsNullOrWhiteSpace(contract.Code)
                || contract.Code is "TRACK_NOT_FOUND" or "TRACK_UNAVAILABLE" or "TRACK_NOT_AVAILABLE";
        }
        catch (JsonException) { return false; }
    }

    private static bool IsTerminalTrackNotFound(System.Net.HttpStatusCode status, string body)
    {
        if (status != System.Net.HttpStatusCode.NotFound)
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var contract = ZarzSignedSessionCoordinator.ParseContract(body);
            return !contract.Retryable
                && contract.RetryMode is "none"
                && contract.Action is "none" or ""
                && contract.Origin is "provider" or "catalog" or ""
                && contract.Code is "TRACK_NOT_FOUND" or "TRACK_UNAVAILABLE" or "TRACK_NOT_AVAILABLE";
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string BuildAcquisitionPath(string outputDir, string asin, string codec, string? key,
        string extension, AmazonDownloadRequest? recording)
    {
        var identity = string.Join('\n', asin.ToUpperInvariant(), codec, key ?? "",
            recording?.TrackName, recording?.ArtistName, recording?.AlbumName, recording?.Isrc,
            recording?.DurationSeconds.ToString(CultureInfo.InvariantCulture), recording?.Quality);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
        return Path.Join(outputDir, $".amazon-{hash}.source{extension}");
    }

    private async Task<HttpResponseMessage> SendZarzDownloadRequestAsync(
        string asin,
        string codec,
        CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new { asin, codec });
        return await ZarzSignedSessionContract.SendTicketedDownloadAsync(
            token => _zarz.RequestTicketAsync(asin, token),
            (ticket, token) => _zarz.SendSignedRequestAsync(
                HttpMethod.Post, ZarzDownloadPath, payload,
                new Dictionary<string, string> { ["X-Zarz-Ticket"] = ticket }, token),
            cancellationToken);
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


    private static string ClassifyDownloadFailure(System.Net.HttpStatusCode statusCode)
    {
        if (statusCode == System.Net.HttpStatusCode.TooManyRequests)
        {
            return "rate_limited";
        }

        return (int)statusCode >= 500 ? "transient" : "offline";
    }

    private static string ResolveAmazonCodec(string? quality)
        => (quality ?? string.Empty).Trim().ToUpperInvariant() switch
        {
            "DOLBY_ATMOS" => "eac3",
            "OPUS" => "opus",
            _ => "flac"
        };

    private static string ResolveAmazonExtension(string requestedCodec, string? actualCodec, string url)
    {
        var codec = string.IsNullOrWhiteSpace(actualCodec) ? requestedCodec : actualCodec.Trim().ToLowerInvariant();
        if (codec.Contains("opus", StringComparison.OrdinalIgnoreCase))
        {
            return ".opus";
        }

        if (codec.Contains("eac3", StringComparison.OrdinalIgnoreCase)
            || codec.Contains("ec-3", StringComparison.OrdinalIgnoreCase)
            || codec.Contains("atmos", StringComparison.OrdinalIgnoreCase))
        {
            return ".m4a";
        }

        return InferAudioExtension(url, FlacExtension);
    }

    private static ZarzMediaResponse? DeserializeZarzMedia(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Array)
        {
            var first = root.EnumerateArray().FirstOrDefault();
            return first.ValueKind == JsonValueKind.Undefined
                ? null
                : first.Deserialize<ZarzMediaResponse>(SerializerOptions);
        }

        if (root.TryGetProperty("data", out var data))
        {
            if (data.ValueKind == JsonValueKind.Array)
            {
                var first = data.EnumerateArray().FirstOrDefault();
                return first.ValueKind == JsonValueKind.Undefined
                    ? null
                    : first.Deserialize<ZarzMediaResponse>(SerializerOptions);
            }

            if (data.ValueKind == JsonValueKind.Object)
            {
                return data.Deserialize<ZarzMediaResponse>(SerializerOptions);
            }
        }

        return root.Deserialize<ZarzMediaResponse>(SerializerOptions);
    }

    private static async Task<string> DecryptAmazonMediaAsync(
        string encryptedPath,
        string decryptionKey,
        string outputDir,
        CancellationToken cancellationToken)
    {
        var ffmpegPath = ResolveFfmpegPath();
        if (string.IsNullOrWhiteSpace(ffmpegPath))
        {
            throw new InvalidOperationException("ffmpeg not available for Amazon decryption.");
        }

        var codec = await TryDetectAudioCodecAsync(encryptedPath, cancellationToken);
        var extension = string.Equals(codec, "flac", StringComparison.OrdinalIgnoreCase) ? FlacExtension : ".m4a";
        var outputPath = Path.Join(outputDir, $"{Guid.NewGuid():N}{extension}");

        var startInfo = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-hide_banner");
        startInfo.ArgumentList.Add("-loglevel");
        startInfo.ArgumentList.Add(ErrorLogLevel);
        startInfo.ArgumentList.Add("-decryption_key");
        startInfo.ArgumentList.Add(decryptionKey.Trim());
        startInfo.ArgumentList.Add("-i");
        startInfo.ArgumentList.Add(encryptedPath);
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("copy");
        startInfo.ArgumentList.Add("-y");
        startInfo.ArgumentList.Add(outputPath);

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start ffmpeg.");
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var stderr = await stderrTask;

        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"ffmpeg decryption failed: {DownloadFileUtilities.TruncateForLog(stderr)}");
        }

        if (!IOFile.Exists(outputPath) || new FileInfo(outputPath).Length <= 0)
        {
            throw new InvalidOperationException("ffmpeg decryption produced no output.");
        }

        DownloadFileUtilities.TryDeleteFile(encryptedPath);
        return outputPath;
    }

    private static async Task<string?> TryDetectAudioCodecAsync(string filePath, CancellationToken cancellationToken)
    {
        var ffprobePath = ResolveFfprobePath();
        if (string.IsNullOrWhiteSpace(ffprobePath))
        {
            return null;
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = ffprobePath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-v");
        startInfo.ArgumentList.Add(ErrorLogLevel);
        startInfo.ArgumentList.Add("-select_streams");
        startInfo.ArgumentList.Add("a:0");
        startInfo.ArgumentList.Add("-show_entries");
        startInfo.ArgumentList.Add("stream=codec_name");
        startInfo.ArgumentList.Add("-of");
        startInfo.ArgumentList.Add("default=noprint_wrappers=1:nokey=1");
        startInfo.ArgumentList.Add(filePath);

        using var process = Process.Start(startInfo);
        if (process == null)
        {
            return null;
        }

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        var stdout = await stdoutTask;
        if (process.ExitCode != 0)
        {
            return null;
        }

        var codec = stdout.Trim();
        return string.IsNullOrWhiteSpace(codec) ? null : codec;
    }

    private static string? ResolveFfmpegPath()
    {
        return DownloadFileUtilities.ResolveExecutablePath(
            OperatingSystem.IsWindows() ? FfmpegExecutableNamesWindows : FfmpegExecutableNamesUnix);
    }

    private static string? ResolveFfprobePath()
    {
        return DownloadFileUtilities.ResolveExecutablePath(
            OperatingSystem.IsWindows() ? FfprobeExecutableNamesWindows : FfprobeExecutableNamesUnix);
    }

    private Task DownloadFileAsync(string url, string outputPath, Func<double, double, Task>? progressCallback, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        return DownloadStreamHelper.DownloadFileAsync(_client, url, outputPath, progressCallback, cancellationToken,
            () => CreateGetRequestWithRandomUserAgent(url),
            () => _logger.LogInformation("Amazon acquisition audio-first-byte elapsedMs={ElapsedMs}",
                (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds));
    }

    private static HttpRequestMessage CreateGetRequestWithRandomUserAgent(string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd(GetRandomUserAgent());
        return request;
    }

    private async Task<string?> TryRenameAndTagAsync(RenameAndTagRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.TrackTitle) || string.IsNullOrWhiteSpace(request.ArtistName))
        {
            return request.FilePath;
        }

        var extension = Path.GetExtension(request.FilePath);
        if (string.IsNullOrWhiteSpace(extension))
        {
            extension = FlacExtension;
        }

        var outputPathContext = new AudioFilePathHelper.AudioPathContext
        {
            OutputDir = request.OutputDir,
            Title = request.TrackTitle,
            Artist = request.ArtistName,
            Album = request.AlbumTitle,
            AlbumArtist = request.AlbumArtist,
            ReleaseDate = request.ReleaseDate,
            TrackNumber = request.SpotifyTrackNumber,
            DiscNumber = request.SpotifyDiscNumber,
            FilenameFormat = request.FilenameFormat,
            IncludeTrackNumber = request.IncludeTrackNumber,
            Position = request.Position,
            UseAlbumTrackNumber = false,
            Sanitize = value => DownloadFileUtilities.SanitizeFilename(value, "Unknown")
        };
        var newPath = AudioFilePathHelper.BuildOutputPath(outputPathContext, extension);
        await EnsureFinalDestinationAllowedAsync(request, newPath);

        try
        {
            if (!string.Equals(request.FilePath, newPath, StringComparison.OrdinalIgnoreCase))
            {
                IOFile.Move(request.FilePath, newPath, overwrite: true);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to rename Amazon download");
            newPath = request.FilePath;
        }

        return newPath;
    }

    private static async Task EnsureExpectedFinalDestinationsAllowedAsync(
        AmazonDownloadRequest request,
        IReadOnlyList<string> expectedPaths,
        CancellationToken cancellationToken)
    {
        foreach (var expectedPath in expectedPaths)
        {
            var decision = await DownloadDedupeService.CheckFinalDestinationAsync(
                DownloadDedupeService.FromEngineDownloadRequest(request, expectedPath),
                cancellationToken);
            if (!decision.Allowed)
            {
                throw new InvalidOperationException(decision.Message ?? "Amazon final destination rejected by dedupe.");
            }
        }
    }

    private static async Task EnsureFinalDestinationAllowedAsync(
        RenameAndTagRequest request,
        string outputPath)
    {
        var decision = await DownloadDedupeService.CheckFinalDestinationAsync(
            new DownloadDedupeRequest
            {
                Isrc = request.Isrc,
                TrackTitle = request.TrackTitle,
                TrackArtist = request.ArtistName,
                TrackPrimaryArtist = NormalizePrimaryArtist(request.ArtistName),
                Album = request.AlbumTitle,
                ReleaseDate = request.ReleaseDate,
                RequestedLocalQualityRank = request.RequestedLocalQualityRank,
                FinalOutputPath = outputPath
            });
        if (!decision.Allowed)
        {
            throw new InvalidOperationException(decision.Message ?? "Amazon final destination rejected by dedupe.");
        }
    }

    private static string? NormalizePrimaryArtist(string? artist)
    {
        if (string.IsNullOrWhiteSpace(artist))
        {
            return null;
        }

        var normalized = artist.Split([',', '&'], 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault();
        return string.IsNullOrWhiteSpace(normalized) ? null : normalized;
    }

    private static string InferAudioExtension(string sourceUrl, string fallback)
    {
        if (Uri.TryCreate(sourceUrl, UriKind.Absolute, out var uri))
        {
            var ext = Path.GetExtension(uri.AbsolutePath);
            if (!string.IsNullOrWhiteSpace(ext))
            {
                return AudioFilePathHelper.NormalizeAudioExtension(ext, FlacExtension);
            }
        }

        return AudioFilePathHelper.NormalizeAudioExtension(fallback, FlacExtension);
    }

    private static string? ExtractAmazonAsin(string amazonUrl)
        => EngineLinkParser.NormalizeAmazonTrackId(amazonUrl)
           ?? EngineLinkParser.TryExtractAmazonTrackId(amazonUrl, TimeSpan.FromMilliseconds(250));

    private static string GetRandomUserAgent()
    {
        var rand = Random.Shared;
        return $"Mozilla/5.0 (Macintosh; Intel Mac OS X 10_{rand.Next(11, 15)}_{rand.Next(4, 9)}) " +
               $"AppleWebKit/{rand.Next(530, 537)}.{rand.Next(30, 37)} (KHTML, like Gecko) " +
               $"Chrome/{rand.Next(80, 105)}.0.{rand.Next(3000, 4500)}.{rand.Next(60, 130)} Safari/{rand.Next(530, 537)}.{rand.Next(30, 37)}";
    }

    private sealed class AmazonAcquisitionState(
        string asin,
        string codec,
        string quality,
        string outputDir,
        Func<double, double, Task>? progressCallback,
        AmazonDownloadRequest? recording,
        CancellationToken cancellationToken,
        bool preserveRequestedAsin = false)
    {
        public string Asin { get; set; } = asin;
        public string Codec { get; } = codec;
        public string Quality { get; } = quality;
        public string OutputDir { get; } = outputDir;
        public Func<double, double, Task>? ProgressCallback { get; } = progressCallback;
        public AmazonDownloadRequest? Recording { get; } = recording;
        public CancellationToken CancellationToken { get; } = cancellationToken;
        public bool PreserveRequestedAsin { get; } = preserveRequestedAsin;
        public bool CatalogChecked { get; set; }
    }

    private sealed record AmazonProviderDownloadResult(
        bool Succeeded,
        string Path,
        Exception? Failure,
        string Asin);

    private sealed record RenameAndTagRequest(
        string FilePath,
        string OutputDir,
        string FilenameFormat,
        bool IncludeTrackNumber,
        int Position,
        string TrackTitle,
        string ArtistName,
        string AlbumTitle,
        string AlbumArtist,
        string ReleaseDate,
        string CoverUrl,
        string Isrc,
        int SpotifyTrackNumber,
        int SpotifyDiscNumber,
        int SpotifyTotalTracks,
        bool EmbedMaxQualityCover,
        DeezSpoTag.Core.Models.Settings.TagSettings? TagSettings,
        int? RequestedLocalQualityRank);

    private sealed class ZarzMediaResponse
    {
        [JsonPropertyName("audio")]
        public ZarzAudioResponse? Audio { get; set; }
    }

    private sealed class ZarzAudioResponse
    {
        [JsonPropertyName("url")]
        public string Url { get; set; } = "";

        [JsonPropertyName("key")]
        public string Key { get; set; } = "";

        [JsonPropertyName("codec")]
        public string Codec { get; set; } = "";
    }
}
