using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeezSpoTag.Integrations.Amazon;
using DeezSpoTag.Integrations.Deezer;
using DeezSpoTag.Integrations.Qobuz;
using DeezSpoTag.Integrations.Tidal;
using DeezSpoTag.Services.Download.Queue;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Web.Services.Notifications;
using Microsoft.Extensions.DependencyInjection;

namespace DeezSpoTag.Web.Services.Updates;

/// <summary>Thrown when an update needs a newer signed-session protocol than this build implements and the caller did not acknowledge it.</summary>
public sealed class PublicApiProtocolUpdateException(string slug)
    : InvalidOperationException($"The {slug} API update requires a newer signed-session protocol than this app implements.")
{
    public string Slug { get; } = slug;
}

/// <summary>Thrown when applying an update while downloads are actively acquiring.</summary>
public sealed class PublicApiUpdateConflictException(string slug)
    : InvalidOperationException($"Downloads are active; the {slug} API update was not applied.")
{
    public string Slug { get; } = slug;
}

public sealed record PublicApiProviderUpdateStatus(
    string Slug,
    string ServiceName,
    string CurrentAppVersion,
    string CurrentExtensionVersion,
    string? LatestExtensionVersion,
    string? LatestAppVersion,
    bool UpdateAvailable,
    bool ProtocolBlocked,
    IReadOnlyList<string> LatestProtocolFeatures,
    bool HasPreviousDefinition,
    string? Error);

public sealed record PublicApiUpdateStatus(
    IReadOnlyList<PublicApiProviderUpdateStatus> Providers,
    DateTimeOffset? CheckedUtc,
    bool IsStale);

/// <summary>
/// Checks the upstream Mornye extension registry for newer public download API
/// definitions and applies data-only updates (app version, gateway base URL,
/// protocol paths, health endpoint) through <see cref="PublicApiDefinitionCatalog"/>.
/// Packages are sha256-verified against the registry and only their
/// <c>manifest.json</c> is read; extension JavaScript is never executed or stored.
/// Protocol-major changes this build does not implement are blocked from automatic
/// application. Mirrors the cadence/caching of <see cref="UpdateCheckService"/>.
/// </summary>
public sealed class PublicApiUpdateService
{
    public const int SupportedSignedSessionMajor = 3;

    private const string RegistryUrl = "https://raw.githubusercontent.com/mornyeapp/Mornye-Extension/main/registry.json";
    private const string RegistryClientName = "PublicApiUpdates";
    private const int MaxPackageBytes = 10 * 1024 * 1024;
    private const int MaxManifestBytes = 2 * 1024 * 1024;
    private static readonly TimeSpan MinCheckInterval = TimeSpan.FromMinutes(15);

    private static readonly IReadOnlyDictionary<string, string> SlugToExtensionId =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["amazon"] = "amazon",
            ["qobuz"] = "qobuz-web",
            ["tidal"] = "tidal-web",
            ["deezer"] = "deezer"
        };

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly PublicApiDefinitionCatalog _catalog;
    private readonly DeezSpoTagSettingsService _settingsService;
    private readonly DownloadQueueRepository _queueRepository;
    private readonly IServiceProvider _serviceProvider;
    private readonly INotificationSink _notifications;
    private readonly ILogger<PublicApiUpdateService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HashSet<string> _attemptedTargets = new(StringComparer.OrdinalIgnoreCase);

    private PublicApiUpdateStatus? _cached;
    private Dictionary<string, PublicApiDefinition> _candidates = new(StringComparer.OrdinalIgnoreCase);

    public PublicApiUpdateService(
        IHttpClientFactory httpClientFactory,
        PublicApiDefinitionCatalog catalog,
        DeezSpoTagSettingsService settingsService,
        DownloadQueueRepository queueRepository,
        IServiceProvider serviceProvider,
        INotificationSink notifications,
        ILogger<PublicApiUpdateService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _catalog = catalog;
        _settingsService = settingsService;
        _queueRepository = queueRepository;
        _serviceProvider = serviceProvider;
        _notifications = notifications;
        _logger = logger;
    }

    public async Task<PublicApiUpdateStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_cached is not null && !IsStale(_cached))
            {
                return _cached;
            }
            return await CheckLockedAsync(force: false, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Live-checks the registry (or returns the cached answer inside the minimum interval unless forced).</summary>
    public async Task<PublicApiUpdateStatus> CheckAsync(bool force = false, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await CheckLockedAsync(force, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool IsStale(PublicApiUpdateStatus status)
        => status.CheckedUtc is null || DateTimeOffset.UtcNow - status.CheckedUtc.Value >= MinCheckInterval;

    private async Task<PublicApiUpdateStatus> CheckLockedAsync(bool force, CancellationToken cancellationToken)
    {
        if (!force && _cached is not null && !IsStale(_cached))
        {
            return _cached with { IsStale = true };
        }

        var checkedUtc = DateTimeOffset.UtcNow;
        Dictionary<string, PublicApiDefinition> candidates = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string> errors = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            var entries = await FetchRegistryEntriesAsync(cancellationToken);
            foreach (var slug in PublicApiDefinitionCatalog.Slugs)
            {
                try
                {
                    var candidate = await TryBuildCandidateAsync(slug, entries, cancellationToken);
                    if (candidate is not null) candidates[slug] = candidate;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // One provider's broken package must not hide the others' answers.
                    errors[slug] = "Update check failed for this API.";
                    _logger.LogWarning(ex, "Public API update check failed for {Slug}.", slug);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Public API update registry check failed.");
            if (_cached is not null)
            {
                return _cached with { IsStale = true };
            }
            foreach (var slug in PublicApiDefinitionCatalog.Slugs)
            {
                errors[slug] = "Update check failed.";
            }
        }

        _candidates = candidates;
        var status = BuildStatus(checkedUtc, isStale: false, errors);
        _cached = status;
        PersistLastCheckLocked(checkedUtc);

        foreach (var provider in status.Providers.Where(p => p.UpdateAvailable))
        {
            await NotifyUpdateAvailableAsync(provider, checkedUtc);
        }
        return status;
    }

    private PublicApiUpdateStatus BuildStatus(
        DateTimeOffset? checkedUtc,
        bool isStale,
        IReadOnlyDictionary<string, string>? errors = null)
    {
        var providers = new List<PublicApiProviderUpdateStatus>();
        foreach (var slug in PublicApiDefinitionCatalog.Slugs)
        {
            var current = _catalog.Get(slug);
            _candidates.TryGetValue(slug, out var candidate);
            var updateAvailable = candidate is not null && IsNewer(current, candidate);
            providers.Add(new PublicApiProviderUpdateStatus(
                Slug: slug,
                ServiceName: current.ServiceName,
                CurrentAppVersion: current.AppVersion,
                CurrentExtensionVersion: current.SourceExtensionVersion,
                LatestExtensionVersion: candidate?.SourceExtensionVersion,
                LatestAppVersion: candidate?.AppVersion,
                UpdateAvailable: updateAvailable,
                ProtocolBlocked: candidate is not null && IsProtocolBlocked(candidate),
                LatestProtocolFeatures: candidate?.ProtocolFeatures ?? [],
                HasPreviousDefinition: _catalog.HasPrevious(slug),
                Error: errors is not null && errors.TryGetValue(slug, out var error) ? error : null));
        }
        return new PublicApiUpdateStatus(providers, checkedUtc, isStale);
    }

    private static bool IsNewer(PublicApiDefinition current, PublicApiDefinition candidate)
        => CompareVersions(candidate.SourceExtensionVersion, current.SourceExtensionVersion) > 0
           || !string.Equals(candidate.AppVersion, current.AppVersion, StringComparison.Ordinal)
           || !string.Equals(candidate.BaseUrl, current.BaseUrl, StringComparison.OrdinalIgnoreCase)
           || !string.Equals(candidate.Endpoint, current.Endpoint, StringComparison.OrdinalIgnoreCase);

    internal static int CompareVersions(string? left, string? right)
    {
        var a = ParseVersion(left);
        var b = ParseVersion(right);
        for (var i = 0; i < Math.Max(a.Length, b.Length); i++)
        {
            var av = i < a.Length ? a[i] : 0;
            var bv = i < b.Length ? b[i] : 0;
            if (av != bv) return av.CompareTo(bv);
        }
        return 0;
    }

    private static int[] ParseVersion(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return [];
        return value.Trim().TrimStart('v').Split('.', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => int.TryParse(part, out var number) ? number : 0)
            .ToArray();
    }

    internal static bool IsProtocolBlocked(PublicApiDefinition candidate)
    {
        foreach (var feature in candidate.ProtocolFeatures)
        {
            if (feature.StartsWith("signedSession@", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(feature["signedSession@".Length..], out var major)
                && major > SupportedSignedSessionMajor)
            {
                return true;
            }
        }
        return false;
    }

    private async Task<Dictionary<string, RegistryEntry>> FetchRegistryEntriesAsync(CancellationToken cancellationToken)
    {
        var client = _httpClientFactory.CreateClient(RegistryClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, RegistryUrl);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        using var response = await client.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Extension registry request failed with HTTP {(int)response.StatusCode}.");
        }

        var entries = new Dictionary<string, RegistryEntry>(StringComparer.OrdinalIgnoreCase);
        using var document = JsonDocument.Parse(body);
        if (document.RootElement.TryGetProperty("extensions", out var extensions)
            && extensions.ValueKind == JsonValueKind.Array)
        {
            foreach (var element in extensions.EnumerateArray())
            {
                var id = ReadString(element, "id");
                if (string.IsNullOrWhiteSpace(id)) continue;
                entries[id] = new RegistryEntry(
                    id,
                    ReadString(element, "version") ?? string.Empty,
                    ReadString(element, "download_url") ?? string.Empty,
                    ReadString(element, "sha256") ?? string.Empty);
            }
        }
        return entries;
    }

    private async Task<PublicApiDefinition?> TryBuildCandidateAsync(
        string slug,
        IReadOnlyDictionary<string, RegistryEntry> entries,
        CancellationToken cancellationToken)
    {
        var current = _catalog.Get(slug);
        var extensionId = SlugToExtensionId[slug];
        if (!entries.TryGetValue(extensionId, out var entry)) return null;

        var extensionNewer = CompareVersions(entry.Version, current.SourceExtensionVersion) > 0;
        var knownNewerAlready = _candidates.TryGetValue(slug, out var known) && IsNewer(current, known);
        if (!extensionNewer && !knownNewerAlready && !string.IsNullOrWhiteSpace(current.SourceExtensionVersion))
        {
            return known;
        }

        var manifest = await FetchVerifiedManifestAsync(entry, cancellationToken);
        return BuildCandidate(current, entry, manifest);
    }

    private async Task<JsonElement> FetchVerifiedManifestAsync(RegistryEntry entry, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(entry.DownloadUrl, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps
            || uri.Host is not ("raw.githubusercontent.com" or "github.com"))
        {
            throw new InvalidOperationException("Extension package URL is not from an allowed host.");
        }

        var client = _httpClientFactory.CreateClient(RegistryClientName);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await client.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Extension package request failed with HTTP {(int)response.StatusCode}.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var memory = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (memory.Length + read > MaxPackageBytes)
            {
                throw new InvalidOperationException("Extension package exceeds the size limit.");
            }
            await memory.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }

        var bytes = memory.ToArray();
        if (!string.IsNullOrWhiteSpace(entry.Sha256))
        {
            var actual = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            if (!string.Equals(actual, entry.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Extension package checksum does not match the registry.");
            }
        }

        using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        var manifestEntry = archive.Entries.FirstOrDefault(e =>
            string.Equals(e.Name, "manifest.json", StringComparison.OrdinalIgnoreCase));
        if (manifestEntry is null)
        {
            throw new InvalidOperationException("Extension package contains no manifest.json.");
        }
        if (manifestEntry.Length > MaxManifestBytes)
        {
            throw new InvalidOperationException("Extension manifest exceeds the size limit.");
        }
        using var manifestStream = manifestEntry.Open();
        using var reader = new StreamReader(manifestStream, Encoding.UTF8);
        var manifestJson = await reader.ReadToEndAsync(cancellationToken);
        return JsonDocument.Parse(manifestJson).RootElement.Clone();
    }

    private static PublicApiDefinition BuildCandidate(
        PublicApiDefinition current,
        RegistryEntry entry,
        JsonElement manifest)
    {
        var signed = manifest.TryGetProperty("signedSession", out var signedElement) ? signedElement : default;
        string? SignedString(string property)
            => signed.ValueKind == JsonValueKind.Object ? ReadString(signed, property) : null;

        var baseUrl = SignedString("baseUrl") ?? current.BaseUrl;
        var healthEndpoint = current.HealthEndpoint;
        string? healthKey = current.HealthServiceKey;
        if (manifest.TryGetProperty("serviceHealth", out var health)
            && health.ValueKind == JsonValueKind.Array
            && health.GetArrayLength() > 0)
        {
            var first = health[0];
            healthEndpoint = ReadString(first, "url") ?? healthEndpoint;
            healthKey = ReadString(first, "serviceKey");
        }

        string ProtocolPath(string key, string fallback)
        {
            if (signed.ValueKind == JsonValueKind.Object
                && signed.TryGetProperty("endpoints", out var endpoints)
                && ReadString(endpoints, key) is { Length: > 0 } path)
            {
                return path;
            }
            return fallback;
        }

        IReadOnlyList<string> features = current.ProtocolFeatures;
        if (manifest.TryGetProperty("requiredRuntimeFeatures", out var featureArray)
            && featureArray.ValueKind == JsonValueKind.Array)
        {
            features = featureArray.EnumerateArray()
                .Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : null)
                .Where(f => !string.IsNullOrWhiteSpace(f))
                .Select(f => f!)
                .ToArray();
        }

        var downloadPath = current.DownloadPath;
        return current with
        {
            AppVersion = SignedString("appVersion") ?? current.AppVersion,
            BaseUrl = baseUrl,
            BootstrapPath = ProtocolPath("bootstrap", current.BootstrapPath),
            ChallengePath = ProtocolPath("challenge", current.ChallengePath),
            ExchangePath = ProtocolPath("exchange", current.ExchangePath),
            RefreshPath = ProtocolPath("refresh", current.RefreshPath),
            SchemeLabel = SignedString("schemeLabel") ?? current.SchemeLabel,
            TimeWindowSeconds = SignedInt(signed, "timeWindowSeconds") ?? current.TimeWindowSeconds,
            HealthEndpoint = healthEndpoint,
            HealthServiceKey = healthKey,
            Endpoint = $"{baseUrl.TrimEnd('/')}{downloadPath}",
            SourceExtensionId = entry.Id,
            SourceExtensionVersion = entry.Version,
            ProtocolFeatures = features
        };
    }

    private sealed record RegistryEntry(string Id, string Version, string DownloadUrl, string Sha256);

    public async Task ApplyAsync(string slug, bool acknowledgeProtocolChange, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!_candidates.TryGetValue(slug, out var candidate))
            {
                await CheckLockedAsync(force: true, cancellationToken);
                _candidates.TryGetValue(slug, out candidate);
            }
            if (candidate is null)
            {
                throw new InvalidOperationException($"No public API update is currently available for {slug}.");
            }
            if (IsProtocolBlocked(candidate) && !acknowledgeProtocolChange)
            {
                throw new PublicApiProtocolUpdateException(slug);
            }
            if (await _queueRepository.HasActiveAcquisitionWorkAsync(cancellationToken))
            {
                throw new PublicApiUpdateConflictException(slug);
            }

            await _catalog.ApplyAsync(candidate, cancellationToken);
            _candidates.Remove(slug);
            _cached = BuildStatus(DateTimeOffset.UtcNow, isStale: false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RollbackAsync(string slug, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!await _catalog.RollbackAsync(slug, cancellationToken))
            {
                throw new InvalidOperationException($"No previous {slug} public API definition is available to roll back to.");
            }
            _candidates.Remove(slug);
            _cached = BuildStatus(DateTimeOffset.UtcNow, isStale: false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Applies available data-only updates when the administrator opted in. Returns how many were applied.</summary>
    public async Task<int> AutoUpdateOnceAsync(CancellationToken cancellationToken = default)
    {
        if (!IsAutoUpdateEnabled()) return 0;

        var status = await CheckAsync(force: false, cancellationToken);
        var applied = 0;
        foreach (var provider in status.Providers.Where(p => p.UpdateAvailable && !p.ProtocolBlocked))
        {
            var target = $"{provider.Slug}@{provider.LatestAppVersion}";
            if (_attemptedTargets.Contains(target)) continue;
            if (!await IsProviderEnabledAsync(provider.Slug, cancellationToken)) continue;
            if (await _queueRepository.HasActiveAcquisitionWorkAsync(cancellationToken))
            {
                // Defer to a later tick rather than interrupting acquisition work.
                return applied;
            }

            _attemptedTargets.Add(target);
            try
            {
                await ApplyAsync(provider.Slug, acknowledgeProtocolChange: false, cancellationToken);
                applied++;
                _logger.LogInformation("Automatically updated the {Slug} public API definition to {AppVersion}.", provider.Slug, provider.LatestAppVersion);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Automatic public API update failed for {Slug}; keeping the current definition.", provider.Slug);
            }
        }
        return applied;
    }

    private async Task<bool> IsProviderEnabledAsync(string slug, CancellationToken cancellationToken)
    {
        var definition = _catalog.Get(slug);
        switch (slug)
        {
            case "amazon":
            {
                var registry = _serviceProvider.GetService<IAmazonPublicProviderRegistry>();
                if (registry is null) return false;
                var providers = await registry.GetProvidersAsync(cancellationToken);
                return providers.Any(p => p.Enabled && string.Equals(p.Id, definition.ProviderId, StringComparison.OrdinalIgnoreCase));
            }
            case "qobuz":
            {
                var registry = _serviceProvider.GetService<IQobuzPublicProviderRegistry>();
                if (registry is null) return false;
                var providers = await registry.GetProvidersAsync(cancellationToken);
                return providers.Any(p => p.Enabled && string.Equals(p.Id, definition.ProviderId, StringComparison.OrdinalIgnoreCase));
            }
            case "tidal":
            {
                var registry = _serviceProvider.GetService<ITidalPublicProviderRegistry>();
                if (registry is null) return false;
                var providers = await registry.GetProvidersAsync(cancellationToken);
                return providers.Any(p => p.Enabled && string.Equals(p.Id, definition.ProviderId, StringComparison.OrdinalIgnoreCase));
            }
            case "deezer":
            {
                var registry = _serviceProvider.GetService<IDeezerPublicProviderRegistry>();
                if (registry is null) return false;
                var providers = await registry.GetProvidersAsync(cancellationToken);
                return providers.Any(p => p.Enabled && string.Equals(p.Id, definition.ProviderId, StringComparison.OrdinalIgnoreCase));
            }
            default:
                return false;
        }
    }

    public bool IsAutoUpdateEnabled() => _settingsService.LoadSettings().PublicApiAutoUpdateEnabled;

    public void SetAutoUpdateEnabled(bool enabled)
    {
        lock (_settingsService)
        {
            var settings = _settingsService.LoadSettings();
            settings.PublicApiAutoUpdateEnabled = enabled;
            _settingsService.SaveSettings(settings);
        }
    }

    private void PersistLastCheckLocked(DateTimeOffset checkedUtc)
    {
        lock (_settingsService)
        {
            var settings = _settingsService.LoadSettings();
            settings.PublicApiLastUpdateCheckUtc = checkedUtc;
            _settingsService.SaveSettings(settings);
        }
    }

    private async Task NotifyUpdateAvailableAsync(PublicApiProviderUpdateStatus provider, DateTimeOffset checkedUtc)
    {
        try
        {
            await _notifications.RaiseAsync(new NotificationRaiseContext(
                NotificationKinds.PublicApiUpdateAvailable,
                $"{provider.ServiceName} public API update available",
                $"App version {provider.LatestAppVersion} is available in Settings under Public API updates."
                    + (provider.ProtocolBlocked ? " It requires a newer app version to apply safely." : string.Empty))
            {
                Severity = "Info",
                DedupeKey = $"{NotificationKinds.PublicApiUpdateAvailable}:{provider.Slug}:{provider.LatestAppVersion}",
                EntityType = "public_api",
                EntityId = provider.Slug
            });
        }
        catch (NotificationPersistenceException)
        {
            _logger.LogWarning("Could not persist the public API update notification for {Slug}.", provider.Slug);
        }
        _ = checkedUtc;
    }

    private static string? ReadString(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object
           && element.TryGetProperty(property, out var value)
           && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? SignedInt(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object
           && element.TryGetProperty(property, out var value)
           && value.TryGetInt32(out var number)
            ? number
            : null;
}
