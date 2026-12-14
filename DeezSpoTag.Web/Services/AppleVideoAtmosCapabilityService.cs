using DeezSpoTag.Services.Download.Apple;
using DeezSpoTag.Services.Download.Apple.Account;
using DeezSpoTag.Services.Apple;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Utils;
using Microsoft.Extensions.Caching.Memory;
using System.Text;
using System.Text.Json;

namespace DeezSpoTag.Web.Services;

public sealed class AppleVideoAtmosCapabilityService : IAppleAtmosCapabilityResolver
{
    private readonly record struct AtmosProbeContext(
        SemaphoreSlim Semaphore,
        Dictionary<string, bool?> Results,
        string AuthorizationToken,
        string MediaUserToken,
        string GetM3u8Port,
        CancellationToken ProbeToken,
        CancellationToken RequestToken);

    private const int MaxConcurrentProbes = 6;
    private static readonly TimeSpan KnownCapabilityCacheLifetime = TimeSpan.FromHours(6);
    private static readonly TimeSpan UnknownCapabilityCacheLifetime = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan MasterManifestCacheLifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan CapabilityBatchBudgetSmallSet = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan CapabilityBatchBudgetLargeSet = TimeSpan.FromSeconds(8);

    private readonly DeezSpoTagSettingsService _settingsService;
    private readonly AppleWebPlaybackClient _webPlaybackClient;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMemoryCache _cache;
    private readonly ILogger<AppleVideoAtmosCapabilityService> _logger;

    public AppleVideoAtmosCapabilityService(
        DeezSpoTagSettingsService settingsService,
        AppleWebPlaybackClient webPlaybackClient,
        IHttpClientFactory httpClientFactory,
        IMemoryCache cache,
        ILogger<AppleVideoAtmosCapabilityService> logger)
    {
        _settingsService = settingsService;
        _webPlaybackClient = webPlaybackClient;
        _httpClientFactory = httpClientFactory;
        _cache = cache;
        _logger = logger;
    }

    public async Task<IReadOnlyDictionary<string, bool?>> GetAtmosCapabilitiesAsync(
        IEnumerable<string> appleIds,
        CancellationToken cancellationToken = default)
    {
        var ids = appleIds
            .Select(value => value?.Trim())
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (ids.Count == 0)
        {
            return new Dictionary<string, bool?>(StringComparer.OrdinalIgnoreCase);
        }

        var (authorizationToken, mediaUserToken, getM3u8Port) = await ReadAuthTokensAsync(cancellationToken);

        var batchBudget = ids.Count <= 30
            ? CapabilityBatchBudgetSmallSet
            : CapabilityBatchBudgetLargeSet;

        using var semaphore = new SemaphoreSlim(MaxConcurrentProbes);
        using var batchBudgetCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        batchBudgetCts.CancelAfter(batchBudget);
        var probeToken = batchBudgetCts.Token;
        var results = new Dictionary<string, bool?>(StringComparer.OrdinalIgnoreCase);
        var context = new AtmosProbeContext(
            semaphore,
            results,
            authorizationToken,
            mediaUserToken,
            getM3u8Port,
            probeToken,
            cancellationToken);
        var tasks = ids.Select(id => ProbeCapabilityForIdAsync(id, context));

        try
        {
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Budget timeout: return partial probe results.
        }
        return results;
    }

    public async Task<bool?> IsAtmosAvailableAsync(
        string appleUrl,
        CancellationToken cancellationToken)
    {
        // An unparseable identity cannot answer either way: unknown, never absent.
        var appleId = ArtworkFallbackHelper.TryExtractAppleTrackId(appleUrl, allowRawNumeric: false);
        if (string.IsNullOrWhiteSpace(appleId))
        {
            return null;
        }

        var capabilities = await GetAtmosCapabilitiesAsync([appleId], cancellationToken);
        if (!capabilities.TryGetValue(appleId, out var available))
        {
            return null;
        }

        // Only a completed explicit probe result may answer. Caller cancellation stays
        // cancellation and never becomes an unknown verdict.
        return available;
    }

    private async Task ProbeCapabilityForIdAsync(string appleId, AtmosProbeContext context)
    {
        var acquired = false;
        try
        {
            await context.Semaphore.WaitAsync(context.ProbeToken);
            acquired = true;
            var capability = await TryProbeCapabilityAsync(appleId, context);
            lock (context.Results)
            {
                context.Results[appleId] = capability;
            }
        }
        catch (OperationCanceledException) when (!context.RequestToken.IsCancellationRequested)
        {
            // Batch budget elapsed: preserve responsiveness and return unknown for remaining IDs.
            lock (context.Results)
            {
                if (!context.Results.ContainsKey(appleId))
                {
                    context.Results[appleId] = null;
                }
            }
        }
        finally
        {
            if (acquired)
            {
                context.Semaphore.Release();
            }
        }
    }

    private async Task<bool?> TryProbeCapabilityAsync(string appleId, AtmosProbeContext context)
    {
        try
        {
            return await ProbeWithCacheAsync(
                appleId,
                context.AuthorizationToken,
                context.MediaUserToken,
                context.GetM3u8Port,
                context.ProbeToken);
        }
        catch (OperationCanceledException) when (!context.RequestToken.IsCancellationRequested)
        {
            // Probe-level timeout/cancel should not fail the whole batch.
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Apple video Atmos probe worker failed for {AppleId}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(appleId));
            }
            return null;
        }
    }

    public static string ResolveAppleId(string? appleId, string? appleUrl)
        => AppleIdParser.Resolve(appleId, appleUrl) ?? string.Empty;

    private async Task<bool?> ProbeWithCacheAsync(
        string appleId,
        string authorizationToken,
        string mediaUserToken,
        string getM3u8Port,
        CancellationToken cancellationToken)
    {
        var cacheKey = BuildCapabilityCacheKey(appleId);
        if (_cache.TryGetValue(cacheKey, out CapabilityCacheEntry? cached) && cached != null)
        {
            return cached.HasAtmos;
        }

        var capability = await ProbeAtmosCapabilityInternalAsync(appleId, authorizationToken, mediaUserToken, getM3u8Port, cancellationToken);
        var ttl = capability.HasValue ? KnownCapabilityCacheLifetime : UnknownCapabilityCacheLifetime;
        _cache.Set(cacheKey, new CapabilityCacheEntry(capability), ttl);
        return capability;
    }

    private async Task<bool?> ProbeAtmosCapabilityInternalAsync(
        string appleId,
        string authorizationToken,
        string mediaUserToken,
        string getM3u8Port,
        CancellationToken cancellationToken)
    {
        try
        {
            string? playlistUrl = null;
            if (!string.IsNullOrWhiteSpace(authorizationToken) && !string.IsNullOrWhiteSpace(mediaUserToken))
            {
                playlistUrl = await _webPlaybackClient.GetWebPlaybackPlaylistAsync(
                    appleId,
                    authorizationToken,
                    mediaUserToken,
                    cancellationToken);
            }

            if (string.IsNullOrWhiteSpace(playlistUrl))
            {
                playlistUrl = await TryGetDeviceEnhancedHlsAsync(appleId, cancellationToken);
            }

            if (string.IsNullOrWhiteSpace(playlistUrl))
            {
                return null;
            }

            var masterText = await GetMasterManifestWithCacheAsync(
                playlistUrl,
                authorizationToken,
                mediaUserToken,
                cancellationToken);
            if (string.IsNullOrWhiteSpace(masterText))
            {
                return null;
            }

            if (HasAtmosMarkersInManifestText(masterText))
            {
                return true;
            }

            var master = AppleHlsManifestParser.ParseMaster(masterText, new Uri(playlistUrl));
            if (master.Variants.Count == 0 && master.Media.Count == 0)
            {
                return null;
            }

            return HasAtmosDownloadCapability(master);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Local probe timeout: treat as unknown capability.
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Apple video Atmos capability probe failed for {AppleId}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(appleId));
            }
            return null;
        }
    }

    private async Task<string?> GetMasterManifestWithCacheAsync(
        string playlistUrl,
        string authorizationToken,
        string mediaUserToken,
        CancellationToken cancellationToken)
    {
        var cacheKey = BuildManifestCacheKey(playlistUrl);
        if (_cache.TryGetValue(cacheKey, out ManifestCacheEntry? cached) && cached != null)
        {
            return cached.Manifest;
        }

        try
        {
            var manifest = await FetchMasterManifestAsync(
                playlistUrl,
                includeAuthHeaders: false,
                authorizationToken,
                mediaUserToken,
                cancellationToken);

            // Some signed HLS playlists still require Apple auth headers.
            if (string.IsNullOrWhiteSpace(manifest)
                && !string.IsNullOrWhiteSpace(authorizationToken)
                && !string.IsNullOrWhiteSpace(mediaUserToken))
            {
                manifest = await FetchMasterManifestAsync(
                    playlistUrl,
                    includeAuthHeaders: true,
                    authorizationToken,
                    mediaUserToken,
                    cancellationToken);
            }

            if (string.IsNullOrWhiteSpace(manifest))
            {
                return null;
            }

            _cache.Set(cacheKey, new ManifestCacheEntry(manifest), MasterManifestCacheLifetime);
            return manifest;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Request timed out while probing a single manifest.
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Apple master manifest fetch failed for {PlaylistUrl}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(playlistUrl));
            }
            return null;
        }
    }

    private async Task<string?> FetchMasterManifestAsync(
        string playlistUrl,
        bool includeAuthHeaders,
        string authorizationToken,
        string mediaUserToken,
        CancellationToken cancellationToken)
    {
        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linkedCts.CancelAfter(TimeSpan.FromSeconds(8));

            using var request = new HttpRequestMessage(HttpMethod.Get, playlistUrl);
            request.Headers.TryAddWithoutValidation("Accept", "application/vnd.apple.mpegurl, application/x-mpegURL;q=0.9, */*;q=0.8");
            request.Headers.TryAddWithoutValidation("User-Agent", AppleUserAgentPool.GetAuthenticatedUserAgent());
            request.Headers.TryAddWithoutValidation("Origin", "https://music.apple.com");
            request.Headers.TryAddWithoutValidation("Referer", "https://music.apple.com/");

            if (includeAuthHeaders)
            {
                request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {authorizationToken}");
                request.Headers.TryAddWithoutValidation("x-apple-music-user-token", mediaUserToken);
                request.Headers.TryAddWithoutValidation("Media-User-Token", mediaUserToken);
                request.Headers.TryAddWithoutValidation("Cookie", $"media-user-token={mediaUserToken}");
                request.Headers.TryAddWithoutValidation("x-apple-renewal", "true");
            }

            var client = _httpClientFactory.CreateClient();
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token);
            if (!response.IsSuccessStatusCode)
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug(
                        "Apple master manifest fetch returned {StatusCode} for {PlaylistUrl} (authHeaders={AuthHeaders}).",
                        response.StatusCode,
                        DeezSpoTag.Core.Security.LogSanitizer.OneLine(playlistUrl),
                        includeAuthHeaders);
                }
                return null;
            }

            var manifest = await response.Content.ReadAsStringAsync(linkedCts.Token);
            return string.IsNullOrWhiteSpace(manifest) ? null : manifest;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static bool HasAtmosDownloadCapability(AppleHlsMasterManifest master)
    {
        var audioEntries = master.Media
            .Where(entry => string.Equals(entry.Type, "AUDIO", StringComparison.OrdinalIgnoreCase))
            .ToList();

        var atmosGroups = audioEntries
            .Where(IsAtmosAudioEntry)
            .Select(entry => entry.GroupId)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var variant in master.Variants)
        {
            if (AppleAtmosHeuristics.ContainsAtmosToken(variant.AudioGroup) || AppleAtmosHeuristics.ContainsAtmosToken(variant.Codecs))
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(variant.AudioGroup) && atmosGroups.Contains(variant.AudioGroup))
            {
                return true;
            }
        }

        return audioEntries.Any(IsAtmosAudioEntry);
    }

    private static bool IsAtmosAudioEntry(AppleHlsMediaEntry entry)
    {
        return AppleAtmosHeuristics.ContainsAtmosToken(entry.GroupId)
            || AppleAtmosHeuristics.ContainsAtmosToken(entry.Name)
            || AppleAtmosHeuristics.ContainsAtmosToken(entry.Uri)
            || AppleAtmosHeuristics.ContainsAtmosToken(entry.Characteristics)
            || AppleAtmosHeuristics.IsAtmosChannels(entry.Channels);
    }

    private static bool HasAtmosMarkersInManifestText(string manifest)
    {
        if (string.IsNullOrWhiteSpace(manifest))
        {
            return false;
        }

        return manifest.Contains("GROUP-ID=\"audio-atmos\"", StringComparison.OrdinalIgnoreCase)
            || manifest.Contains("CHANNELS=\"16/JOC\"", StringComparison.OrdinalIgnoreCase)
            || manifest.Contains("VALUE=\"Atmos\"", StringComparison.OrdinalIgnoreCase)
            || manifest.Contains("com.apple.hls.quality\",VALUE=\"Atmos\"", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<(string AuthorizationToken, string MediaUserToken, string GetM3u8Port)> ReadAuthTokensAsync(
        CancellationToken cancellationToken)
    {
        var settings = _settingsService.LoadSettings();
        var authorizationToken = string.IsNullOrWhiteSpace(settings.AppleMusic?.AuthorizationToken)
            ? settings.AuthorizationToken
            : settings.AppleMusic.AuthorizationToken;
        var mediaUserToken = settings.AppleMusic?.MediaUserToken ?? string.Empty;
        var getM3u8Port = settings.AppleMusic?.GetM3u8Port ?? "127.0.0.1:20020";

        authorizationToken = authorizationToken?.Trim() ?? string.Empty;
        mediaUserToken = mediaUserToken.Trim();
        getM3u8Port = getM3u8Port.Trim();

        if (!string.IsNullOrWhiteSpace(authorizationToken) && !string.IsNullOrWhiteSpace(mediaUserToken))
        {
            return (authorizationToken, mediaUserToken, getM3u8Port);
        }

        var nativeTokens = await TryReadNativeTokensAsync(cancellationToken);
        if (!string.IsNullOrWhiteSpace(nativeTokens.AuthorizationToken))
        {
            authorizationToken = nativeTokens.AuthorizationToken;
        }

        if (!string.IsNullOrWhiteSpace(nativeTokens.MediaUserToken))
        {
            mediaUserToken = nativeTokens.MediaUserToken;
        }

        return (authorizationToken, mediaUserToken, getM3u8Port);
    }

    private async Task<(string AuthorizationToken, string MediaUserToken)> TryReadNativeTokensAsync(
        CancellationToken cancellationToken)
    {
        var client = AppleNativeAccountSessionLoader.GetOrCreateClient(
            _httpClientFactory.CreateClient("AppleNativeAccount"));
        if (client is null)
        {
            return (string.Empty, string.Empty);
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(2));

            var mediaUserToken = string.Empty;
            try
            {
                var mediaToken = await client.MediaUserTokenAsync(forceRefresh: false, timeoutCts.Token);
                mediaUserToken = mediaToken.Token?.Trim() ?? string.Empty;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Apple Atmos probe native media token lookup failed.");
            }

            var authorizationToken = string.Empty;
            try
            {
                authorizationToken = (await client.DeveloperTokenAsync(timeoutCts.Token))?.Trim() ?? string.Empty;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Apple Atmos probe native dev token lookup failed.");
            }

            if ((!string.IsNullOrWhiteSpace(authorizationToken) || !string.IsNullOrWhiteSpace(mediaUserToken))
                && _logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(
                    "Apple Atmos probe using native account tokens (auth={HasAuth}, music={HasMusic}).",
                    !string.IsNullOrWhiteSpace(authorizationToken),
                    !string.IsNullOrWhiteSpace(mediaUserToken));
            }

            return (authorizationToken, mediaUserToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (string.Empty, string.Empty);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Apple Atmos probe native token read failed.");
            }

            return (string.Empty, string.Empty);
        }
    }

    private async Task<string?> TryGetDeviceEnhancedHlsAsync(
        string appleId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(appleId))
        {
            return null;
        }

        var client = AppleNativeAccountSessionLoader.GetOrCreateClient(
            _httpClientFactory.CreateClient("AppleNativeAccount"));
        if (client is null)
        {
            return null;
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));
            var dispatch = await client.DispatchAsync(appleId, timeoutCts.Token);
            return string.IsNullOrWhiteSpace(dispatch.MasterUrl) ? null : dispatch.MasterUrl.Trim();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Apple Atmos probe native dispatch failed for {AppleId}", DeezSpoTag.Core.Security.LogSanitizer.OneLine(appleId));
            }

            return null;
        }
    }

    private static string BuildCapabilityCacheKey(string appleId)
        => $"apple:video:atmos-capability:v3:{appleId}";

    private static string BuildManifestCacheKey(string playlistUrl)
        => $"apple:video:master-manifest:{playlistUrl}";

    private sealed record CapabilityCacheEntry(bool? HasAtmos);
    private sealed record ManifestCacheEntry(string Manifest);
}
