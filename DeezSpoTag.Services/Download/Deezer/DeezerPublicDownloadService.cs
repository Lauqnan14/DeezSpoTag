using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeezSpoTag.Integrations.Deezer;
using DeezSpoTag.Services.Crypto;
using DeezSpoTag.Services.Download.Fallback;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Shared.Utils;
using DeezSpoTag.Services.Utils;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DeezSpoTag.Services.Download.Deezer;

public sealed record DeezerPublicDownloadDescriptor(
    string Url,
    bool RequiresDecryption,
    string MediaTrackId,
    string SourceFormat);

public interface IDeezerPublicDownloadService
{
    Task<ZarzSessionStatus> GetPublicDownloadSessionStatusAsync(CancellationToken cancellationToken);
    Task<bool> HasPublicDownloadSessionAsync(CancellationToken cancellationToken);
    Task<bool> PeekPublicDownloadSessionAsync(CancellationToken cancellationToken);

    /// <summary>Background keep-alive for a verified stored session (see ZarzSessionClient.RefreshSessionIfDueAsync). Default no-op for hosts without a Zarz client.</summary>
    Task<bool> RefreshPublicDownloadSessionIfDueAsync(CancellationToken cancellationToken)
        => Task.FromResult(false);
    Task<string?> BeginPublicDownloadVerificationAsync(CancellationToken cancellationToken, string? publicAppBaseUrl = null);
    Task CompletePublicDownloadVerificationAsync(string grant, CancellationToken cancellationToken);
    Task<bool> IsEligibleAsync(CancellationToken cancellationToken);
    Task<DeezerPublicDownloadDescriptor> ResolveDownloadAsync(string trackId, CancellationToken cancellationToken);
    Task<(string Path, DeezerPublicDownloadDescriptor Descriptor)> AcquireToFileAsync(string trackId, string outputPath, CancellationToken cancellationToken);
    Task<string> AcquireToFileAsync(DeezerPublicDownloadDescriptor descriptor, string outputPath, CancellationToken cancellationToken);
}

/// <summary>
/// Zarz signed-session Deezer acquisition, ported from the Mornye Deezer extension's
/// resolver flow: a signed ticket for the track URL, a signed descriptor request to
/// <c>/dl/dzr</c>, then a direct CDN download that is Blowfish-decrypted client-side
/// when the descriptor says so. This is the fallback route inside the Deezer engine
/// step; the ARL gateway route remains primary.
/// </summary>
public sealed class DeezerPublicDownloadService : IDeezerPublicDownloadService
{
    private const string DeezerSource = "deezer";
    private const string DeezerBaseUrl = "https://www.deezer.com";
    private static readonly Regex MediaSongIdRegex = new(
        @"/media/(?:\d+/){1,6}(\d{3,})/[0-9a-f]{16,}\.[a-z0-9]+(?:[?#]|$)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        TimeSpan.FromMilliseconds(250));
    private static readonly JsonSerializerOptions SerializerOptions = new() { PropertyNameCaseInsensitive = true };
    private const int MaxConcurrentProviderResolutions = 2;
    private static readonly SemaphoreSlim ProviderResolutionGate = new(MaxConcurrentProviderResolutions, MaxConcurrentProviderResolutions);

    private readonly ILogger<DeezerPublicDownloadService> _logger;
    private readonly IDeezerPublicProviderRegistry _publicProviderRegistry;
    private readonly HttpClient _client;
    private readonly IServiceProvider _serviceProvider;
    private readonly ZarzSessionClient _zarz;

    public DeezerPublicDownloadService(
        ILogger<DeezerPublicDownloadService> logger,
        IDeezerPublicProviderRegistry publicProviderRegistry,
        ZarzSignedSessionCoordinator zarzSessions,
        IServiceProvider serviceProvider,
        Func<ZarzSessionClientOptions>? zarzOptionsResolver = null)
    {
        _logger = logger;
        _publicProviderRegistry = publicProviderRegistry;
        _serviceProvider = serviceProvider;
        _client = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
        _zarz = new ZarzSessionClient(
            new ZarzSessionClientOptions(
                DeezerSource, "Deezer", "deezer@1.3.5", "https://api.zarz.moe/v2", "/dl/dzr", "dzr",
                ZarzSignedSessionContract.BuildBootstrapQuery,
                ZarzSignedSessionContract.ResolveVerificationUrl,
                ZarzSignedSessionContract.ExchangeGrantAsync,
                ZarzSignedSessionContract.RefreshPath),
            () => _client, zarzSessions, zarzOptionsResolver,
            (stage, elapsedMs, succeeded) =>
            {
                _logger.LogInformation(
                    "Deezer acquisition {Stage} elapsedMs={ElapsedMs} succeeded={Succeeded}",
                    stage, elapsedMs, succeeded);
                DeezSpoTag.Services.Download.Shared.DownloadStageMetrics.Record(
                    "acquisition_" + stage, elapsedMs);
            });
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

    /// <summary>Passive local snapshot only: true when an enabled provider exists, is not cooling down, and the stored signed session is currently usable. Performs no gateway probe and never refreshes or bootstraps; active admission goes through <see cref="ResolveDownloadAsync"/>, which recovers an expired stored session through the shared signed path.</summary>
    public async Task<bool> IsEligibleAsync(CancellationToken cancellationToken)
    {
        var providers = await _publicProviderRegistry.GetProvidersAsync(cancellationToken);
        var enabled = providers.Where(static provider => provider.Enabled).ToArray();
        if (enabled.Length == 0) return false;
        foreach (var provider in enabled)
        {
            if (await _publicProviderRegistry.IsCoolingDownAsync(provider.Id, cancellationToken)) continue;
            if (!provider.RequiresVerification || await _zarz.HasUsableSessionAsync(cancellationToken)) return true;
        }
        return false;
    }

    public async Task<DeezerPublicDownloadDescriptor> ResolveDownloadAsync(string trackId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalizedId = NormalizeTrackId(trackId)
            ?? throw new InvalidOperationException("Deezer public download requires a valid Deezer track ID.");
        var providers = (await _publicProviderRegistry.GetProvidersAsync(cancellationToken))
            .Where(static provider => provider.Enabled)
            .ToArray();
        if (providers.Length == 0)
        {
            throw new InvalidOperationException("No enabled Deezer public download API provider.");
        }

        Exception? lastFailure = null;
        foreach (var provider in providers)
        {
            var stopwatch = Stopwatch.StartNew();
            await ProviderResolutionGate.WaitAsync(cancellationToken);
            try
            {
                if (await _publicProviderRegistry.IsCoolingDownAsync(provider.Id, cancellationToken))
                {
                    var cooldown = new InvalidOperationException("Deezer public download provider is cooling down until its advertised retry time.");
                    var now = DateTimeOffset.UtcNow;
                    DateTimeOffset? retryAt = provider.CooldownUntil is { } candidateUntil && candidateUntil > now
                        ? candidateUntil
                        : null;
                    if (retryAt is null)
                    {
                        var current = (await _publicProviderRegistry.GetProvidersAsync(cancellationToken))
                            .FirstOrDefault(candidate => candidate.Id == provider.Id);
                        retryAt = current?.CooldownUntil is { } currentUntil && currentUntil > now
                            ? currentUntil
                            : null;
                    }
                    if (retryAt is { } until)
                    {
                        FallbackFailureClassifier.AttachProviderDeferral(cooldown, until);
                    }
                    lastFailure ??= cooldown;
                    continue;
                }

                var descriptor = await ResolveFromProviderAsync(normalizedId, cancellationToken);
                stopwatch.Stop();
                await _publicProviderRegistry.RecordSuccessAsync(provider.Id, stopwatch.ElapsedMilliseconds, cancellationToken);
                return descriptor;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                stopwatch.Stop();
                lastFailure = ex;
                await RecordZarzFailureAsync(provider.Id, ex, stopwatch.ElapsedMilliseconds, cancellationToken);
                if (ZarzSignedSessionContract.ClassifyProviderFailure(ex, DateTimeOffset.UtcNow).RequiresVerification)
                {
                    break;
                }
            }
            finally
            {
                ProviderResolutionGate.Release();
            }
        }

        throw lastFailure ?? new InvalidOperationException("Deezer download URL not available.");
    }

    private async Task<DeezerPublicDownloadDescriptor> ResolveFromProviderAsync(string normalizedId, CancellationToken cancellationToken)
    {
        var trackUrl = $"{DeezerBaseUrl}/track/{Uri.EscapeDataString(normalizedId)}";
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            id = normalizedId,
            type = "track",
            platform = "deezer",
            url = trackUrl
        });
        using var response = await ZarzSignedSessionContract.SendTicketedDownloadAsync(
            token => _zarz.RequestTicketAsync(trackUrl, token),
            (ticket, token) => _zarz.SendSignedRequestAsync(
                HttpMethod.Post, _zarz.DownloadPath, payload,
                new Dictionary<string, string> { ["X-Zarz-Ticket"] = ticket }, token),
            cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var failure = new HttpRequestException(
                ZarzSessionClient.BuildFailure("Deezer download API", response, body), null, response.StatusCode);
            FallbackFailureClassifier.AttachProviderErrorContract(failure, body);
            var retryAfter = ZarzSignedSessionContract.ReadRetryAfterSeconds(response, body);
            if (retryAfter.HasValue)
            {
                failure.Data[FallbackFailureClassifier.ProviderRetryAfterUtc] =
                    DateTimeOffset.UtcNow.AddSeconds(retryAfter.Value);
            }
            throw failure;
        }
        if (string.IsNullOrWhiteSpace(body))
        {
            throw new InvalidDataException("Deezer Zarz provider returned an empty response.");
        }

        return ParseDescriptor(body, normalizedId);
    }

    public static DeezerPublicDownloadDescriptor ParseDescriptor(string body, string requestedTrackId)
    {
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("success", out var success)
            || success.ValueKind != JsonValueKind.True)
        {
            var message = ReadString(root, "message");
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(message) ? "Deezer resolver did not return a download URL." : message);
        }

        var url = ResolveDownloadUrl(root);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var mediaUri)
            || mediaUri.Scheme is not ("http" or "https"))
        {
            throw new InvalidOperationException("Deezer resolver did not return a download URL.");
        }

        var requiresDecryption = ResolveRequiresDecryption(root);
        var descriptorTrackId = root.TryGetProperty("deezer_track_id", out var mediaId)
            && mediaId.ValueKind == JsonValueKind.Number ? mediaId.GetRawText() : ReadString(root, "deezer_track_id");
        var mediaTrackId = NormalizeTrackId(descriptorTrackId)
            ?? NormalizeTrackId(MediaSongIdFromUrl(url))
            ?? NormalizeTrackId(requestedTrackId)
            ?? throw new InvalidDataException("Deezer resolver did not return a usable track ID.");
        var sourceFormat = ReadString(root, "deezer_source_format") ?? ReadString(root, "deezer_format") ?? "FLAC";
        return new DeezerPublicDownloadDescriptor(url, requiresDecryption, mediaTrackId, sourceFormat.Trim());
    }

    private static string? NormalizeTrackId(string? value)
    {
        var candidate = value?.Trim();
        const string prefix = "deezer:";
        if (candidate?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true
            && !candidate.StartsWith("deezer:track:", StringComparison.OrdinalIgnoreCase))
        {
            candidate = candidate[prefix.Length..];
        }

        return Uri.TryCreate(candidate, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
            ? EngineLinkParser.TryExtractDeezerTrackId(candidate)
            : TrackIdNormalization.NormalizeDeezerTrackIdOrNull(candidate);
    }

    private static string ResolveDownloadUrl(JsonElement root)
    {
        var directDownloadable = ReadBool(root, "direct_downloadable");
        var directUrl = ReadString(root, "direct_download_url");
        if (directDownloadable == true && !string.IsNullOrWhiteSpace(directUrl)) return directUrl!;
        var downloadUrl = ReadString(root, "download_url");
        if (!string.IsNullOrWhiteSpace(downloadUrl)) return downloadUrl!;
        return directUrl ?? string.Empty;
    }

    private static bool ResolveRequiresDecryption(JsonElement root)
    {
        var explicitFlag = ReadBool(root, "requires_client_decryption");
        if (explicitFlag.HasValue) return explicitFlag.Value;
        var directDownloadable = ReadBool(root, "direct_downloadable");
        if (directDownloadable.HasValue) return !directDownloadable.Value;
        return ReadBool(root, "deezer_encrypted") ?? false;
    }

    public static string MediaSongIdFromUrl(string url)
    {
        var match = MediaSongIdRegex.Match(url ?? string.Empty);
        return match.Success ? match.Groups[1].Value : string.Empty;
    }

    private static string? ReadString(JsonElement root, string property)
        => root.ValueKind == JsonValueKind.Object
           && root.TryGetProperty(property, out var value)
           && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool? ReadBool(JsonElement root, string property)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(property, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(value.GetString(), out var parsed) => parsed,
            _ => null
        };
    }

    public async Task<(string Path, DeezerPublicDownloadDescriptor Descriptor)> AcquireToFileAsync(string trackId, string outputPath, CancellationToken cancellationToken)
    {
        var descriptor = await ResolveDownloadAsync(trackId, cancellationToken);
        await DownloadDescriptorToFileAsync(descriptor, outputPath, cancellationToken);
        return (outputPath, descriptor);
    }

    public async Task<string> AcquireToFileAsync(DeezerPublicDownloadDescriptor descriptor, string outputPath, CancellationToken cancellationToken)
    {
        await DownloadDescriptorToFileAsync(descriptor, outputPath, cancellationToken);
        return outputPath;
    }

    private async Task DownloadDescriptorToFileAsync(DeezerPublicDownloadDescriptor descriptor, string outputPath, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
        var audioStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        void OnFirstByte() => _logger.LogInformation(
            "Deezer acquisition audio-first-byte elapsedMs={ElapsedMs}",
            (long)System.Diagnostics.Stopwatch.GetElapsedTime(audioStarted).TotalMilliseconds);

        if (!descriptor.RequiresDecryption)
        {
            await DownloadStreamHelper.DownloadFileAsync(_client, descriptor.Url, outputPath, null,
                cancellationToken, onFirstByte: OnFirstByte);
            EnsureAudioFile(outputPath);
            return;
        }

        var encryptedPath = BuildEncryptedTempPath(outputPath);
        try
        {
            await DownloadStreamHelper.DownloadFileAsync(_client, descriptor.Url, encryptedPath, null,
                cancellationToken, onFirstByte: OnFirstByte);
            using var scope = _serviceProvider.CreateScope();
            var decryptor = scope.ServiceProvider.GetRequiredService<DecryptionStreamProcessor>();
            var keyTrack = new DeezSpoTag.Core.Models.Track { Id = descriptor.MediaTrackId };
            await decryptor.DecryptFileAsync(encryptedPath, outputPath, keyTrack, cancellationToken);
            EnsureAudioFile(outputPath);
            return;
        }
        finally
        {
            try { DownloadFileUtilities.TryDeleteFile(encryptedPath); } catch { /* best effort */ }
        }
    }

    private static void EnsureAudioFile(string path)
    {
        if (!File.Exists(path) || new FileInfo(path).Length == 0)
        {
            throw new InvalidDataException("Deezer download produced an empty file.");
        }
    }

    private static string BuildEncryptedTempPath(string outputPath)
    {
        var dotIndex = outputPath.LastIndexOf('.');
        var dirIndex = outputPath.LastIndexOf(Path.DirectorySeparatorChar);
        if (dotIndex <= dirIndex) return outputPath + ".encrypted";
        return string.Concat(outputPath.AsSpan(0, dotIndex), ".encrypted", outputPath.AsSpan(dotIndex));
    }

    private async Task RecordZarzFailureAsync(
        string providerId, Exception exception, long responseTimeMs, CancellationToken cancellationToken)
    {
        var decision = ZarzSignedSessionContract.ClassifyProviderFailure(exception, DateTimeOffset.UtcNow);
        FallbackFailureClassifier.AttachProviderRetryAfterUtc(exception, decision.RetryAtUtc);
        if (decision.HealthCategory is null) return;
        await _publicProviderRegistry.RecordFailureAsync(
            providerId, decision.FailureClass, responseTimeMs, decision.RetryAtUtc, cancellationToken);
    }
}
