using System.Text.Json;
using DeezSpoTag.Services.Security;
using DeezSpoTag.Services.Utils;

namespace DeezSpoTag.Services.Download.Shared;

/// <summary>
/// One public download API definition: the registry-facing fields (id/kind/endpoints/
/// verification/capabilities) plus the signed-session fields an update may change
/// (app version, gateway base URL, protocol paths). <see cref="Capabilities"/> is
/// compile-time only (Tidal) and is never persisted; it is restored from the defaults.
/// </summary>
public sealed record PublicApiDefinition(
    string Slug,
    string ServiceName,
    string ProviderId,
    string DisplayName,
    string Kind,
    string Endpoint,
    string? HealthEndpoint,
    string? HealthServiceKey,
    string? Region,
    bool RequiresVerification,
    object? Capabilities,
    string AppVersion,
    string BaseUrl,
    string DownloadPath,
    string ResourcePrefix,
    string BootstrapPath,
    string ChallengePath,
    string ExchangePath,
    string RefreshPath,
    string TicketPath,
    string SchemeLabel,
    int TimeWindowSeconds,
    string SourceExtensionId,
    string SourceExtensionVersion,
    IReadOnlyList<string> ProtocolFeatures)
{
    public ZarzSessionClientOptions ToZarzOptions() => new(
        Slug,
        ServiceName,
        AppVersion,
        BaseUrl,
        DownloadPath,
        ResourcePrefix,
        ZarzSignedSessionContract.BuildBootstrapQuery,
        ZarzSignedSessionContract.ResolveVerificationUrl,
        ZarzSignedSessionContract.ExchangeGrantAsync,
        RefreshPath)
    {
        BootstrapPath = BootstrapPath,
        ChallengePath = ChallengePath,
        ExchangePath = ExchangePath,
        TicketPath = TicketPath,
        SchemeLabel = SchemeLabel,
        TimeWindowSeconds = TimeWindowSeconds
    };
}

/// <summary>
/// Runtime source of truth for public download API definitions. Compiled-in defaults
/// are the values the app ships with; an administrator-applied update (see the
/// public-api update service) swaps an immutable snapshot and persists overrides in
/// the protected credential store, so updates take effect without a restart and the
/// previous definition stays available for rollback. In-flight requests keep the
/// snapshot they started with because callers capture <see cref="Get"/> once per
/// operation.
/// </summary>
public sealed class PublicApiDefinitionCatalog
{
    public static readonly IReadOnlyList<string> Slugs = ["amazon", "qobuz", "tidal", "deezer"];

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly object _sync = new();
    private readonly ProtectedCredentialFileStore? _store;
    private readonly string? _overridesPath;
    private readonly Dictionary<string, PublicApiDefinition> _defaults;
    private volatile IReadOnlyDictionary<string, PublicApiDefinition> _snapshot;
    private readonly Dictionary<string, PublicApiDefinition> _previous = new(StringComparer.OrdinalIgnoreCase);

    public PublicApiDefinitionCatalog(
        ProtectedCredentialFileStore? store = null,
        string? overridesPath = null,
        IReadOnlyList<PublicApiDefinition>? defaults = null)
    {
        _store = store;
        _overridesPath = overridesPath;
        _defaults = (defaults ?? CreateDefaults()).ToDictionary(d => d.Slug, StringComparer.OrdinalIgnoreCase);
        _snapshot = new Dictionary<string, PublicApiDefinition>(_defaults, StringComparer.OrdinalIgnoreCase);
        if (_store is not null && !string.IsNullOrWhiteSpace(_overridesPath))
        {
            LoadOverridesNoLock();
        }
    }

    public static IReadOnlyList<PublicApiDefinition> CreateDefaults() =>
    [
        new(
            Slug: "amazon",
            ServiceName: "Amazon",
            ProviderId: "zarz-api",
            DisplayName: "zarz",
            Kind: "download",
            Endpoint: "https://api.zarz.moe/v2/dl/amazeamazeamaze",
            HealthEndpoint: "https://api.zarz.moe/v2/health",
            HealthServiceKey: null,
            Region: null,
            RequiresVerification: true,
            Capabilities: null,
            AppVersion: "amzn@2.3.12",
            BaseUrl: "https://api.zarz.moe/v2",
            DownloadPath: "/dl/amazeamazeamaze",
            ResourcePrefix: "amazeamazeamaze",
            BootstrapPath: "/bootstrap",
            ChallengePath: "/challenge",
            ExchangePath: "/session/exchange",
            RefreshPath: ZarzSignedSessionContract.RefreshPath,
            TicketPath: "/tickets",
            SchemeLabel: ZarzSignedSessionContract.SchemeLabel,
            TimeWindowSeconds: ZarzSignedSessionContract.TimeWindowSeconds,
            SourceExtensionId: "amazon",
            SourceExtensionVersion: "2.3.21",
            ProtocolFeatures: ["signedSession@1", "sessionGrant@1", "preparedContext@1"]),
        new(
            Slug: "qobuz",
            ServiceName: "Qobuz",
            ProviderId: "zarz-v2",
            DisplayName: "zarz",
            Kind: "zarz-v2",
            Endpoint: "https://api.zarz.moe/v2/dl/qbz",
            HealthEndpoint: "https://api.zarz.moe/v1/health",
            HealthServiceKey: "qobuz",
            Region: null,
            RequiresVerification: true,
            Capabilities: null,
            AppVersion: "qobuz-web@1.2.21",
            BaseUrl: "https://api.zarz.moe/v2",
            DownloadPath: "/dl/qbz",
            ResourcePrefix: "qbz",
            BootstrapPath: "/bootstrap",
            ChallengePath: "/challenge",
            ExchangePath: "/session/exchange",
            RefreshPath: ZarzSignedSessionContract.RefreshPath,
            TicketPath: "/tickets",
            SchemeLabel: ZarzSignedSessionContract.SchemeLabel,
            TimeWindowSeconds: ZarzSignedSessionContract.TimeWindowSeconds,
            SourceExtensionId: "qobuz-web",
            SourceExtensionVersion: "1.2.28",
            ProtocolFeatures: ["signedSession@3", "sessionGrant@1", "preparedContext@1", "deferredPreview@1"]),
        new(
            Slug: "tidal",
            ServiceName: "Tidal",
            ProviderId: "zarz",
            DisplayName: "zarz",
            Kind: "zarz",
            Endpoint: "https://api.zarz.moe/v2/dl/tid",
            HealthEndpoint: "https://api.zarz.moe/v1/health",
            HealthServiceKey: "tidal",
            Region: null,
            RequiresVerification: true,
            Capabilities: new DeezSpoTag.Integrations.Tidal.TidalPublicProviderCapabilities(
                SupportsMetadata: false,
                SupportsStereo: true,
                SupportsAtmos: true,
                SupportsDirectAssets: true,
                SupportsManifests: true),
            AppVersion: "tidal-web@1.2.5",
            BaseUrl: "https://api.zarz.moe/v2",
            DownloadPath: "/dl/tid",
            ResourcePrefix: "tid",
            BootstrapPath: "/bootstrap",
            ChallengePath: "/challenge",
            ExchangePath: "/session/exchange",
            RefreshPath: ZarzSignedSessionContract.RefreshPath,
            TicketPath: "/tickets",
            SchemeLabel: ZarzSignedSessionContract.SchemeLabel,
            TimeWindowSeconds: ZarzSignedSessionContract.TimeWindowSeconds,
            SourceExtensionId: "tidal-web",
            SourceExtensionVersion: "1.2.18",
            ProtocolFeatures: ["signedSession@3", "sessionGrant@1", "downloadSegments@1"]),
        new(
            Slug: "deezer",
            ServiceName: "Deezer",
            ProviderId: "zarz-api",
            DisplayName: "zarz",
            Kind: "zarz-v2",
            Endpoint: "https://api.zarz.moe/v2/dl/dzr",
            HealthEndpoint: "https://api.zarz.moe/v1/health",
            HealthServiceKey: "deezer",
            Region: null,
            RequiresVerification: true,
            Capabilities: null,
            AppVersion: "deezer@1.3.5",
            BaseUrl: "https://api.zarz.moe/v2",
            DownloadPath: "/dl/dzr",
            ResourcePrefix: "dzr",
            BootstrapPath: "/bootstrap",
            ChallengePath: "/challenge",
            ExchangePath: "/session/exchange",
            RefreshPath: ZarzSignedSessionContract.RefreshPath,
            TicketPath: "/tickets",
            SchemeLabel: ZarzSignedSessionContract.SchemeLabel,
            TimeWindowSeconds: ZarzSignedSessionContract.TimeWindowSeconds,
            SourceExtensionId: "deezer",
            SourceExtensionVersion: "1.3.12",
            ProtocolFeatures: ["signedSession@1", "sessionGrant@1", "patternedFileTransform@1", "preparedContext@1"])
    ];

    public IReadOnlyDictionary<string, PublicApiDefinition> Snapshot => _snapshot;

    public bool TryGet(string? slug, out PublicApiDefinition definition)
    {
        definition = null!;
        if (string.IsNullOrWhiteSpace(slug)) return false;
        return _snapshot.TryGetValue(slug.Trim(), out definition!);
    }

    public PublicApiDefinition Get(string slug)
        => TryGet(slug, out var definition)
            ? definition
            : throw new ArgumentOutOfRangeException(nameof(slug), slug, "Unknown public API slug.");

    public Func<ZarzSessionClientOptions> BuildOptionsResolver(string slug)
        => () => Get(slug).ToZarzOptions();

    public bool HasPrevious(string slug)
    {
        lock (_sync)
        {
            return slug is not null && _previous.ContainsKey(slug.Trim());
        }
    }

    /// <summary>Atomically makes <paramref name="definition"/> current for its slug, remembering the replaced definition for rollback, and persists when a store is configured.</summary>
    public async Task ApplyAsync(PublicApiDefinition definition, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (!_defaults.ContainsKey(definition.Slug))
        {
            throw new ArgumentOutOfRangeException(nameof(definition), definition.Slug, "Unknown public API slug.");
        }
        if (string.IsNullOrWhiteSpace(definition.AppVersion)
            || string.IsNullOrWhiteSpace(definition.BaseUrl)
            || string.IsNullOrWhiteSpace(definition.Endpoint))
        {
            throw new ArgumentException("Public API definition requires an app version, base URL and endpoint.", nameof(definition));
        }

        PublicApiOverrideFile file;
        lock (_sync)
        {
            var next = new Dictionary<string, PublicApiDefinition>(_snapshot, StringComparer.OrdinalIgnoreCase);
            _previous[definition.Slug] = next[definition.Slug];
            // Capabilities are compile-time only; an applied update never changes them.
            next[definition.Slug] = definition with { Capabilities = _defaults[definition.Slug].Capabilities };
            _snapshot = next;
            file = CaptureFileNoLock();
        }
        await PersistAsync(file, cancellationToken);
    }

    /// <summary>Swaps the current and previous definitions for a slug (one-step undo; rolling back again re-applies).</summary>
    public async Task<bool> RollbackAsync(string slug, CancellationToken cancellationToken)
    {
        PublicApiOverrideFile file;
        lock (_sync)
        {
            var key = (slug ?? string.Empty).Trim();
            if (!_previous.TryGetValue(key, out var previous)) return false;
            var next = new Dictionary<string, PublicApiDefinition>(_snapshot, StringComparer.OrdinalIgnoreCase);
            _previous[key] = next[key];
            next[key] = previous;
            _snapshot = next;
            file = CaptureFileNoLock();
        }
        await PersistAsync(file, cancellationToken);
        return true;
    }

    private PublicApiOverrideFile CaptureFileNoLock() => new(
        _snapshot.ToDictionary(p => p.Key, p => PublicApiDefinitionDto.From(p.Value), StringComparer.OrdinalIgnoreCase),
        _previous.ToDictionary(p => p.Key, p => PublicApiDefinitionDto.From(p.Value), StringComparer.OrdinalIgnoreCase));

    private async Task PersistAsync(PublicApiOverrideFile file, CancellationToken cancellationToken)
    {
        if (_store is null || string.IsNullOrWhiteSpace(_overridesPath)) return;
        await _store.WriteTextAsync(
            _overridesPath,
            JsonSerializer.Serialize(file, JsonOptions),
            cancellationToken);
    }

    private void LoadOverridesNoLock()
    {
        try
        {
            // Singleton construction happens once at startup; the file is small.
            var json = _store!.ReadTextAndMigrateAsync(_overridesPath!, CancellationToken.None)
                .GetAwaiter().GetResult();
            if (string.IsNullOrWhiteSpace(json)) return;
            var file = JsonSerializer.Deserialize<PublicApiOverrideFile>(json, JsonOptions);
            if (file is null) return;
            var next = new Dictionary<string, PublicApiDefinition>(_defaults, StringComparer.OrdinalIgnoreCase);
            foreach (var pair in file.Current ?? new Dictionary<string, PublicApiDefinitionDto>())
            {
                var restored = pair.Value.ToDefinition(_defaults);
                if (restored is not null) next[restored.Slug] = restored;
            }
            foreach (var pair in file.Previous ?? new Dictionary<string, PublicApiDefinitionDto>())
            {
                var restored = pair.Value.ToDefinition(_defaults);
                if (restored is not null) _previous[restored.Slug] = restored;
            }
            _snapshot = next;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Corrupt/unreadable overrides fall back to shipped defaults rather than
            // failing startup; the next successful apply rewrites the file.
            _snapshot = new Dictionary<string, PublicApiDefinition>(_defaults, StringComparer.OrdinalIgnoreCase);
            _previous.Clear();
        }
    }

    private sealed record PublicApiOverrideFile(
        Dictionary<string, PublicApiDefinitionDto>? Current,
        Dictionary<string, PublicApiDefinitionDto>? Previous);

    private sealed record PublicApiDefinitionDto(
        string Slug,
        string ServiceName,
        string ProviderId,
        string DisplayName,
        string Kind,
        string Endpoint,
        string? HealthEndpoint,
        string? HealthServiceKey,
        string? Region,
        bool RequiresVerification,
        string AppVersion,
        string BaseUrl,
        string DownloadPath,
        string ResourcePrefix,
        string BootstrapPath,
        string ChallengePath,
        string ExchangePath,
        string RefreshPath,
        string TicketPath,
        string SchemeLabel,
        int TimeWindowSeconds,
        string SourceExtensionId,
        string SourceExtensionVersion,
        IReadOnlyList<string>? ProtocolFeatures)
    {
        internal static PublicApiDefinitionDto From(PublicApiDefinition d) => new(
            d.Slug, d.ServiceName, d.ProviderId, d.DisplayName, d.Kind, d.Endpoint,
            d.HealthEndpoint, d.HealthServiceKey, d.Region, d.RequiresVerification,
            d.AppVersion, d.BaseUrl, d.DownloadPath, d.ResourcePrefix,
            d.BootstrapPath, d.ChallengePath, d.ExchangePath, d.RefreshPath, d.TicketPath,
            d.SchemeLabel, d.TimeWindowSeconds, d.SourceExtensionId, d.SourceExtensionVersion,
            d.ProtocolFeatures);

        internal PublicApiDefinition? ToDefinition(IReadOnlyDictionary<string, PublicApiDefinition> defaults)
        {
            if (string.IsNullOrWhiteSpace(Slug) || !defaults.TryGetValue(Slug, out var fallback))
            {
                return null;
            }
            return new PublicApiDefinition(
                Slug, ServiceName, ProviderId, DisplayName, Kind, Endpoint,
                HealthEndpoint, HealthServiceKey, Region, RequiresVerification,
                fallback.Capabilities,
                AppVersion, BaseUrl, DownloadPath, ResourcePrefix,
                BootstrapPath, ChallengePath, ExchangePath, RefreshPath, TicketPath,
                SchemeLabel, TimeWindowSeconds, SourceExtensionId, SourceExtensionVersion,
                ProtocolFeatures ?? fallback.ProtocolFeatures);
        }
    }
}
