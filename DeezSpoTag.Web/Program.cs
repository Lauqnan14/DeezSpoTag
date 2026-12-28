using DeezSpoTag.Services.Authentication;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Extensions;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Services.Library.Dj;
using DeezSpoTag.Services.Library.Sonic;
using DeezSpoTag.Services.Runtime;
using DeezSpoTag.Services.Utils;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Services.CoverPort;
using DeezSpoTag.Web.Data;
using DeezSpoTag.Web.Models;
using DeezSpoTag.Integrations;
using DeezSpoTag.Integrations.Qobuz;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using System.Security.Claims;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using DeezSpoTag.Web.Configuration;
using DeezSpoTag.Web.Filters;
using Microsoft.Net.Http.Headers;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.WebUtilities;
using System.Threading.RateLimiting;
using System.Reflection;
using Microsoft.AspNetCore.ResponseCompression;
using System.IO.Compression;

namespace DeezSpoTag.Web;

public partial class Program
{
    protected Program()
    {
    }

    private const string UnknownValue = "unknown";
    private const string MissingValue = "missing";
    private const string DataDirEnv = "DEEZSPOTAG_DATA_DIR";
    private const string ConfigDirEnv = "DEEZSPOTAG_CONFIG_DIR";
    private const string DataPathAliasEnv = "DEEZSPOTAG_DATA_PATH";
    private const string DataProtectionKeysEnv = "DEEZSPOTAG_DATA_PROTECTION_KEYS_DIR";
    private const string BrowserCacheResetCookieName = "deezspotag-browser-cache-reset-v1";
    private const string ContainerDataRoot = "/data";
    private static readonly string[] AdditionalCompressedMimeTypes =
    {
        "application/json",
        "application/javascript",
        "text/javascript",
        "application/manifest+json"
    };
    private static FixedWindowRateLimiterOptions CreateFixedWindowLimiterOptions(int permitLimit) => new()
    {
        PermitLimit = permitLimit,
        Window = TimeSpan.FromMinutes(1),
        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
        QueueLimit = 0,
        AutoReplenishment = true
    };

    public static async Task Main(string[] args)
    {
        ApplyLocalRuntimeParityEnvironment();

        var builder = WebApplication.CreateBuilder(args);
        builder.Logging.AddConsole(options =>
        {
            options.QueueFullMode = Microsoft.Extensions.Logging.Console.ConsoleLoggerQueueFullMode.DropWrite;
            options.MaxQueueLength = 8192;
        });
        var startupState = new DeezSpoTag.Web.Services.StartupStateService();
        builder.Services.AddSingleton(startupState);
        builder.Services.AddSingleton<DeezSpoTag.Web.Services.StartupWorkerRegistry>();
        builder.Services.AddSingleton(new DeezSpoTag.Web.Services.StartupWorkerDescriptor(
            typeof(Program).FullName ?? nameof(Program),
            "MandatoryStartupInitialization",
            StartupWorkerCategory.Critical.ToString(),
            "Path resolution, data protection setup, DB path setup, schema creation, identity creation, and bootstrap account enforcement before HTTP bind."));
        var libraryDataDir = ConfigureDataDirectories();
        AppDataPathResolver.ConsolidateLegacySettingsCopies(
            libraryDataDir,
            AppDataPathResolver.GetLegacySettingsDataRoots(
                builder.Environment.ContentRootPath, AppContext.BaseDirectory));
        RecordStartupCheckpoint(startupState, null, "paths resolved");
        ConfigureDataProtection(builder.Services, libraryDataDir);
        RecordStartupCheckpoint(startupState, null, "data protection ready");
        ConfigureTlsRuntime(builder.Configuration);
        var identityConnectionString = ConfigureDatabaseConnections(builder, libraryDataDir);
        RecordStartupCheckpoint(startupState, null, "db paths ready");
        ConfigureBindUrls(builder);

        ConfigureCoreServices(builder.Services);
        ConfigureIdentityServices(builder.Services, identityConnectionString);
        builder.Services.Configure<LoginConfiguration>(builder.Configuration.GetSection("LoginConfiguration"));
        builder.Services.Configure<QobuzApiConfig>(builder.Configuration.GetSection("Qobuz"));
        builder.Services.Configure<DeezSpoTag.Web.Services.Updates.AppVersionOptions>(
            builder.Configuration.GetSection(DeezSpoTag.Web.Services.Updates.AppVersionOptions.SectionName));
        RegisterApplicationServices(builder.Services, builder.Configuration);

        var app = builder.Build();
        RecordStartupCheckpoint(startupState, app.Logger, "app built");
        LogBuildDetails(app);
        await InitializeApplicationAsync(app);
        ConfigurePipeline(app, builder.Configuration);
        MapApplicationEndpoints(app);
        LogApplicationStarted(app);

        await app.RunAsync();
    }

    static void ApplyLocalRuntimeParityEnvironment()
    {
        string? envFile = FindNearestEnvFile();
        string? envBaseDir = null;
        if (!string.IsNullOrWhiteSpace(envFile))
        {
            envBaseDir = Path.GetDirectoryName(envFile);
            LoadDotEnvWithoutOverridingExisting(envFile);
        }

        ApplyPathAliasFallback(DataDirEnv, DataPathAliasEnv, envBaseDir);
        ApplyPathAliasFallback(ConfigDirEnv, DataPathAliasEnv, envBaseDir);
        RemapContainerOnlyDataPathsForHostRuntime(envBaseDir);

        var configuredKeysDir = Environment.GetEnvironmentVariable(DataProtectionKeysEnv);
        if (!string.IsNullOrWhiteSpace(configuredKeysDir))
        {
            var normalizedKeysDir = ResolveConfiguredPath(configuredKeysDir, envBaseDir);
            Environment.SetEnvironmentVariable(DataProtectionKeysEnv, normalizedKeysDir);
        }

    }

    static string? FindNearestEnvFile()
    {
        var current = new DirectoryInfo(Path.GetFullPath(Directory.GetCurrentDirectory()));
        for (var depth = 0; depth < 10 && current != null; depth++)
        {
            var candidate = Path.Join(current.FullName, ".env");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            current = current.Parent;
        }

        return null;
    }

    static void LoadDotEnvWithoutOverridingExisting(string envFilePath)
    {
        foreach (var rawLine in File.ReadLines(envFilePath).Select(static rawLine => rawLine.Trim()))
        {
            if (string.IsNullOrWhiteSpace(rawLine) || rawLine.StartsWith('#'))
            {
                continue;
            }

            var line = rawLine;
            if (line.StartsWith("export ", StringComparison.OrdinalIgnoreCase))
            {
                line = line[7..].TrimStart();
            }

            var separatorIndex = line.IndexOf('=');
            if (separatorIndex <= 0)
            {
                continue;
            }

            var key = line[..separatorIndex].Trim();
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(key)))
            {
                continue;
            }

            var value = line[(separatorIndex + 1)..].Trim();
            value = TrimDotEnvValue(value);
            Environment.SetEnvironmentVariable(key, value);
        }
    }

    static string TrimDotEnvValue(string value)
    {
        if (IsQuotedDotEnvValue(value))
        {
            return value[1..^1];
        }

        var hashIndex = value.IndexOf(" #", StringComparison.Ordinal);
        if (hashIndex >= 0)
        {
            value = value[..hashIndex].TrimEnd();
        }

        return value;
    }

    static bool IsQuotedDotEnvValue(string value)
    {
        return value.Length >= 2 && (HasMatchingQuote(value, '"') || HasMatchingQuote(value, '\''));
    }

    static bool HasMatchingQuote(string value, char quote)
    {
        return value[0] == quote && value[^1] == quote;
    }

    static void ApplyPathAliasFallback(string targetEnv, string aliasEnv, string? envBaseDir)
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(targetEnv)))
        {
            return;
        }

        var aliasValue = Environment.GetEnvironmentVariable(aliasEnv);
        if (string.IsNullOrWhiteSpace(aliasValue))
        {
            return;
        }

        Environment.SetEnvironmentVariable(targetEnv, ResolveConfiguredPath(aliasValue, envBaseDir));
    }

    static string ResolveConfiguredPath(string pathValue, string? envBaseDir)
    {
        var trimmed = pathValue.Trim();
        if (Path.IsPathRooted(trimmed))
        {
            return Path.GetFullPath(trimmed);
        }

        var baseDir = string.IsNullOrWhiteSpace(envBaseDir)
            ? Directory.GetCurrentDirectory()
            : envBaseDir;
        return Path.GetFullPath(trimmed, baseDir);
    }

    static void RemapContainerOnlyDataPathsForHostRuntime(string? envBaseDir)
    {
        if (IsRunningInContainer())
        {
            return;
        }

        var dataPathAlias = Environment.GetEnvironmentVariable(DataPathAliasEnv);
        if (string.IsNullOrWhiteSpace(dataPathAlias))
        {
            return;
        }

        var hostDataRoot = ResolveConfiguredPath(dataPathAlias, envBaseDir);
        RemapContainerDataRootEnv(DataDirEnv, hostDataRoot);
        RemapContainerDataRootEnv(ConfigDirEnv, hostDataRoot);
        RemapContainerDataProtectionKeys(hostDataRoot);
    }

    static void RemapContainerDataRootEnv(string envKey, string hostDataRoot)
    {
        var value = Environment.GetEnvironmentVariable(envKey);
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        var trimmed = value.Trim();
        if (string.Equals(trimmed, ContainerDataRoot, StringComparison.OrdinalIgnoreCase))
        {
            Environment.SetEnvironmentVariable(envKey, hostDataRoot);
        }
    }

    static void RemapContainerDataProtectionKeys(string hostDataRoot)
    {
        var value = Environment.GetEnvironmentVariable(DataProtectionKeysEnv);
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        var trimmed = value.Trim();
        if (!trimmed.StartsWith(ContainerDataRoot, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (trimmed.Length == ContainerDataRoot.Length)
        {
            Environment.SetEnvironmentVariable(DataProtectionKeysEnv, hostDataRoot);
            return;
        }

        var nextChar = trimmed[ContainerDataRoot.Length];
        if (nextChar != '/' && nextChar != '\\')
        {
            return;
        }

        var relative = trimmed[(ContainerDataRoot.Length + 1)..]
            .Replace('\\', Path.DirectorySeparatorChar)
            .Replace('/', Path.DirectorySeparatorChar);
        var mapped = Path.GetFullPath(Path.Join(hostDataRoot, relative));
        Environment.SetEnvironmentVariable(DataProtectionKeysEnv, mapped);
    }

    static bool IsRunningInContainer()
    {
        var env = Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER");
        if (string.Equals(env, "true", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return File.Exists("/.dockerenv");
    }

    static string ConfigureDataDirectories()
    {
        var workersDataDir = AppDataPathResolver.GetDefaultWorkersDataDir();
        var configuredConfigDir = AppDataPathResolver.NormalizeConfiguredDataRoot(Environment.GetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR"));
        var configuredDataDir = AppDataPathResolver.NormalizeConfiguredDataRoot(Environment.GetEnvironmentVariable("DEEZSPOTAG_DATA_DIR"));
        const string webDataMarker = "/DeezSpoTag.Web/Data";

        if (!string.IsNullOrWhiteSpace(configuredConfigDir)
            && configuredConfigDir.Replace('\\', '/').Contains(webDataMarker, StringComparison.OrdinalIgnoreCase))
        {
            configuredConfigDir = null;
        }

        if (!string.IsNullOrWhiteSpace(configuredDataDir)
            && configuredDataDir.Replace('\\', '/').Contains(webDataMarker, StringComparison.OrdinalIgnoreCase))
        {
            configuredDataDir = null;
        }

        // Keep the host .NET app aligned with the canonical Workers runtime root.
        // Legacy ../DeezSpoTag.Workers/Data causes shared-data path drift locally.
        if (AppDataPathResolver.IsLegacyWorkersDataDir(configuredConfigDir))
        {
            configuredConfigDir = null;
        }

        if (AppDataPathResolver.IsLegacyWorkersDataDir(configuredDataDir))
        {
            configuredDataDir = null;
        }

        if (!string.IsNullOrWhiteSpace(configuredConfigDir)
            && !string.IsNullOrWhiteSpace(configuredDataDir)
            && !string.Equals(configuredConfigDir, configuredDataDir, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Configured data roots diverge: DEEZSPOTAG_CONFIG_DIR='{configuredConfigDir}' and DEEZSPOTAG_DATA_DIR='{configuredDataDir}'. Set one unified path.");
        }

        string dataDir;
        if (!string.IsNullOrWhiteSpace(configuredDataDir))
        {
            dataDir = configuredDataDir;
        }
        else if (!string.IsNullOrWhiteSpace(configuredConfigDir))
        {
            dataDir = configuredConfigDir;
        }
        else
        {
            dataDir = workersDataDir;
        }

        Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", dataDir);
        Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", dataDir);
        Directory.CreateDirectory(dataDir);
        return dataDir;
    }

    static void ConfigureDataProtection(IServiceCollection services, string dataDir)
    {
        var configuredKeyDirectory = Environment.GetEnvironmentVariable("DEEZSPOTAG_DATA_PROTECTION_KEYS_DIR");
        var keyDirectory = string.IsNullOrWhiteSpace(configuredKeyDirectory)
            ? Path.GetFullPath(Path.Join(dataDir, "security", "data-protection-keys"))
            : Path.GetFullPath(configuredKeyDirectory.Trim());
        Directory.CreateDirectory(keyDirectory);
        HardenDataProtectionKeyDirectoryPermissions(keyDirectory);
        Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_PROTECTION_KEYS_DIR", keyDirectory);
        Console.WriteLine($"Data Protection Keys: {keyDirectory}");

        services
            .AddDataProtection()
            .SetApplicationName("DeezSpoTag")
            .PersistKeysToFileSystem(new DirectoryInfo(keyDirectory));
    }

    static void HardenDataProtectionKeyDirectoryPermissions(string keyDirectory)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(
                keyDirectory,
                UnixFileMode.UserRead |
                UnixFileMode.UserWrite |
                UnixFileMode.UserExecute);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.WriteLine($"Warning: Failed to restrict Data Protection key directory permissions for '{keyDirectory}': {ex.Message}");
        }
    }

    static void ConfigureTlsRuntime(IConfiguration configuration)
    {
        var allowInsecureTls = DeezSpoTag.Services.Utils.TlsPolicy.AllowInsecure(configuration);
        var allowLegacyTls = DeezSpoTag.Services.Utils.TlsPolicy.AllowLegacy(configuration);

        if (allowInsecureTls || allowLegacyTls)
        {
            Console.WriteLine("TLS security override requested, but only TLS 1.2+ with certificate validation is allowed.");
        }

    }

    static string ConfigureDatabaseConnections(WebApplicationBuilder builder, string libraryDataDir)
    {
        var libraryDbPath = AppDataPathResolver.ResolveDbPathStrict(libraryDataDir, "library", "deezspotag.db");
        var libraryConnectionString = $"Data Source={libraryDbPath}";
        builder.Configuration["ConnectionStrings:Library"] = libraryConnectionString;
        Environment.SetEnvironmentVariable("LIBRARY_DB", libraryConnectionString);

        var queueDbPath = AppDataPathResolver.ResolveDbPathStrict(libraryDataDir, "queue", "queue.db");
        var queueConnectionString = $"Data Source={queueDbPath}";
        builder.Configuration["ConnectionStrings:Queue"] = queueConnectionString;
        Environment.SetEnvironmentVariable("QUEUE_DB", queueConnectionString);
        builder.Configuration["DataDirectory"] = libraryDataDir;

        var identityDbPath = AppDataPathResolver.ResolveDbPathStrict(libraryDataDir, "identity", "deezspotag-identity.db");
        var identityConnectionString = $"Data Source={identityDbPath}";
        builder.Configuration["ConnectionStrings:Identity"] = identityConnectionString;
        Environment.SetEnvironmentVariable("IDENTITY_DB", identityConnectionString);

        Console.WriteLine($"Library DB: {libraryDbPath}");
        Console.WriteLine($"Queue DB: {queueDbPath}");
        Console.WriteLine($"Data Dir: {Path.GetFullPath(libraryDataDir)}");
        Console.WriteLine($"Identity DB: {identityDbPath}");
        return identityConnectionString;
    }

    static void ConfigureBindUrls(WebApplicationBuilder builder)
    {
        var bindUrls = builder.Configuration["Web:BindUrls"];
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_URLS"))
            && string.IsNullOrWhiteSpace(bindUrls))
        {
            builder.WebHost.ConfigureKestrel(options => options.ListenLocalhost(8668));
            return;
        }

        if (!string.IsNullOrWhiteSpace(bindUrls))
        {
            builder.WebHost.UseUrls(bindUrls);
        }
    }

    static void ConfigureCoreServices(IServiceCollection services)
    {
        services.AddResponseCompression(options =>
        {
            options.EnableForHttps = true;
            options.Providers.Add<BrotliCompressionProvider>();
            options.Providers.Add<GzipCompressionProvider>();
            options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(AdditionalCompressedMimeTypes).Distinct();
        });
        services.Configure<BrotliCompressionProviderOptions>(options =>
        {
            options.Level = CompressionLevel.Fastest;
        });
        services.Configure<GzipCompressionProviderOptions>(options =>
        {
            options.Level = CompressionLevel.Fastest;
        });
        services.AddControllersWithViews(options =>
        {
            options.Filters.Add<ApiTokenAwareAntiforgeryFilter>();
        });
        services.AddRazorPages();
        services.AddSingleton<DeezSpoTag.Web.Services.MediaServerLibraryPinUnlockService>();
        services.AddHttpClient(Options.DefaultName, client => client.Timeout = TimeSpan.FromSeconds(20));
        // TEMPORARY INVESTIGATION DIAGNOSTIC (not for commit): inert unless DEEZSPOTAG_HTTP_TRACE is set.
        services.ConfigureAll<Microsoft.Extensions.Http.HttpClientFactoryOptions>(options =>
            options.HttpMessageHandlerBuilderActions.Add(builder =>
                builder.AdditionalHandlers.Add(new DeezSpoTag.Web.Services.ProviderRequestTraceHandler())));
        // Cover-art proxy for allow-listed image CDNs. Redirects are not followed so an allowed
        // host cannot bounce the request to an internal address.
        services.AddHttpClient(Controllers.Api.ExternalImagesApiController.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(20))
            .ConfigurePrimaryHttpMessageHandler(static () => new HttpClientHandler
            {
                AllowAutoRedirect = false
            });
        services.AddAntiforgery(options =>
        {
            options.HeaderName = "X-CSRF-TOKEN";
            options.Cookie.Name = "deezspotag.csrf";
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = Microsoft.AspNetCore.Http.SameSiteMode.Strict;
            options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        });
        services.Configure<HostOptions>(options =>
        {
            options.ServicesStartConcurrently = true;
            options.ServicesStopConcurrently = true;
        });
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy("AuthEndpoints", context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? UnknownValue,
                    factory: _ => CreateFixedWindowLimiterOptions(8)));
            options.AddPolicy("DefaultApi", context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? UnknownValue,
                    factory: _ => CreateFixedWindowLimiterOptions(1000)));
            options.AddPolicy("SensitiveWrites", context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? UnknownValue,
                    factory: _ => CreateFixedWindowLimiterOptions(120)));
        });
        services.AddCoverPortingServices();
        services.AddMemoryCache();
        services.AddSingleton<BackgroundWorkCoordinator>();
        services.AddSingleton<QuickTagService>();
        services.AddSingleton<QuickTagTagSourceService>();
        services.AddHttpClient<DeezSpoTag.Web.Services.PlaylistCoverService>();
        services.AddHttpClient<DeezSpoTag.Web.Services.QobuzAccountProfileService>();
        services.AddHttpClient<DeezSpoTag.Integrations.Plex.PlexApiClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        });
        services.AddHttpClient<DeezSpoTag.Integrations.Jellyfin.JellyfinApiClient>();
        services.AddHttpClient<DeezSpoTag.Integrations.Navidrome.NavidromeApiClient>();
        services.AddHttpClient<DeezSpoTag.Integrations.YouTube.YouTubeDataApiClient>();
        // The resolution search. It is a separate client from the Data API one on purpose: it is
        // unauthenticated, never touches the user's YouTube account, and costs no Data API quota,
        // so it must not inherit an OAuth token the Data API client would attach.
        services.AddHttpClient<DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient>();
        services.AddSingleton<DeezSpoTag.Web.Services.YouTubePlaybackResolver>(sp => new(
            sp.GetRequiredService<DeezSpoTag.Services.Settings.DeezSpoTagSettingsService>(), sp.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>(),
            sp.GetRequiredService<IHttpClientFactory>(), AppDataPaths.GetDataRoot(sp.GetRequiredService<IWebHostEnvironment>()),
            Path.Join(sp.GetRequiredService<IWebHostEnvironment>().ContentRootPath, "Tools", "youtube_playback_runtime")));
        services.AddHttpClient("YouTubePlaybackBootstrap", client => client.Timeout = TimeSpan.FromSeconds(15))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        services.AddHttpClient("YouTubeStreaming", client => client.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        // Notification webhooks. Redirects are not followed so an accepted endpoint cannot bounce
        // the delivery to an internal address, and the connection target is re-validated as
        // permitted (private LAN allowed) so a DNS answer that changed since the URL check cannot
        // silently retarget the request.
        services.AddHttpClient(DeezSpoTag.Web.Services.Notifications.NotificationService.WebhookHttpClientName, client => client.Timeout = TimeSpan.FromSeconds(15))
            .RemoveAllLoggers() // An endpoint path can contain a credential; the notification sender records only safe diagnostics.
            .ConfigurePrimaryHttpMessageHandler(static () => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                ConnectCallback = static async (context, cancellationToken) =>
                {
                    var host = context.DnsEndPoint.Host;
                    var port = context.DnsEndPoint.Port;
                    var probeHost = host.Contains(':') ? $"[{host}]" : host;
                    if (!await OutboundUrlGuard.IsAllowedRemoteUriAsync(
                            new UriBuilder("http", probeHost, port).Uri,
                            null,
                            cancellationToken,
                            allowPrivateLan: true))
                    {
                        throw new HttpRequestException("Notification webhook destination is not permitted.");
                    }

                    var permitted = (await Dns.GetHostAddressesAsync(host, cancellationToken))
                        .Where(address => OutboundUrlGuard.IsAddressPermitted(address, allowPrivateLan: true))
                        .ToArray();
                    if (permitted.Length == 0)
                    {
                        throw new HttpRequestException("Notification webhook destination is not permitted.");
                    }

                    Exception? lastError = null;
                    foreach (var address in permitted)
                    {
                        try
                        {
                            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                            await socket.ConnectAsync(address, port, cancellationToken);
                            return new NetworkStream(socket, ownsSocket: true);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            lastError = ex;
                        }
                    }

                    throw new HttpRequestException("Notification webhook connection failed.", lastError);
                }
            });
          services.AddSingleton<DeezSpoTag.Web.Services.YouTubeMusicTokenProvider>();
          services.AddSingleton<IPlaylistSyncTarget>(sp =>
              new DeezSpoTag.Integrations.YouTube.YouTubeMusicPlaylistSyncTarget(
                  sp.GetRequiredService<DeezSpoTag.Integrations.YouTube.YouTubeDataApiClient>(),
                  sp.GetRequiredService<DeezSpoTag.Web.Services.YouTubeMusicTokenProvider>()
                      .GetAccessTokenAsync));
          services.AddSingleton<DeezSpoTag.Web.Services.PlexConnectionProvider>();
          services.AddSingleton<IPlaylistSyncTarget>(sp =>
              new DeezSpoTag.Integrations.Plex.PlexPlaylistSyncTarget(
                  sp.GetRequiredService<DeezSpoTag.Integrations.Plex.PlexApiClient>(),
                  sp.GetRequiredService<DeezSpoTag.Web.Services.PlexConnectionProvider>().GetAsync));
          services.AddSingleton<DeezSpoTag.Web.Services.NavidromeConnectionProvider>();
          services.AddSingleton<IPlaylistSyncTarget>(sp =>
              new DeezSpoTag.Integrations.Navidrome.NavidromePlaylistSyncTarget(
                  sp.GetRequiredService<DeezSpoTag.Integrations.Navidrome.NavidromeApiClient>(),
                  sp.GetRequiredService<DeezSpoTag.Web.Services.NavidromeConnectionProvider>().GetAsync));
          services.AddSingleton<DeezSpoTag.Web.Services.JellyfinConnectionProvider>();
          services.AddSingleton<IPlaylistSyncTarget>(sp =>
              new DeezSpoTag.Integrations.Jellyfin.JellyfinPlaylistSyncTarget(
                  sp.GetRequiredService<DeezSpoTag.Integrations.Jellyfin.JellyfinApiClient>(),
                  sp.GetRequiredService<DeezSpoTag.Web.Services.JellyfinConnectionProvider>().GetAsync));
          services.AddSingleton<PlaylistSyncReconciler>();
          // The scheduled-pass reader. Shared with the API controller so a scheduled sync and a
          // manual one read the same playlist the same way.
          services.AddSingleton<DeezSpoTag.Web.Services.LibraryPlaylistSourceResolver>();
          services.AddSingleton<DeezSpoTag.Web.Services.PlaylistSyncScheduleStore>();
          services.AddHostedService(sp =>
          {
              var sourceResolver = sp.GetRequiredService<DeezSpoTag.Web.Services.LibraryPlaylistSourceResolver>();
              var candidates = sp.GetService<DeezSpoTag.Web.Services.IWatchlistTrackCandidateSource>();
              return new DeezSpoTag.Web.Services.PlaylistSyncSchedulerService(
                  sp.GetRequiredService<DeezSpoTag.Web.Services.PlaylistSyncScheduleStore>(),
                  async (server, id, ct) =>
                  {
                      var playlist = await sourceResolver.ResolveAsync(server, id, ct);
                      return playlist is null
                          ? null
                          : new DeezSpoTag.Web.Services.PlaylistSyncPassSource(playlist);
                  },
                  candidates is null
                      ? (Func<string, string, CancellationToken, Task<IReadOnlyList<DeezSpoTag.Web.Services.PlaylistTrackCandidate>>>)
                        ((_, _, _) => Task.FromResult<IReadOnlyList<DeezSpoTag.Web.Services.PlaylistTrackCandidate>>(
                            Array.Empty<DeezSpoTag.Web.Services.PlaylistTrackCandidate>()))
                      : candidates.GetPlaylistTrackCandidatesAsync,
                  sp.GetRequiredService<DeezSpoTag.Web.Services.PlaylistSyncService>(),
                  sp.GetRequiredService<ILogger<DeezSpoTag.Web.Services.PlaylistSyncSchedulerService>>(),
                  sp.GetRequiredService<DeezSpoTag.Services.Library.LibraryRepository>());
          });
          // One transport PER PLATFORM, not one shared instance. The transport paces requests
          // because each provider's rate limit is per account, and a shared pacer would let a long
          // Spotify write throttle Deezer even though the two have nothing to do with each other.
          foreach (var platformClient in new[]
                   {
                       "PlaylistSyncSpotify", "PlaylistSyncDeezer", "PlaylistSyncQobuz",
                       "PlaylistSyncTidal", "PlaylistSyncAppleMusic"
                   })
          {
              services.AddHttpClient(platformClient, client => client.Timeout = TimeSpan.FromSeconds(30));
          }

          services.AddSingleton<DeezSpoTag.Web.Services.PlatformSyncConnectionProvider>();
          services.AddSingleton(sp =>
          {
              // The write client is given the session the app's own pathfinder reads already use,
              // so there is exactly one answer to "which Spotify account is signed in".
              DeezSpoTag.Web.Services.SpotifyPathfinderMetadataClient pathfinder =
                  sp.GetRequiredService<DeezSpoTag.Web.Services.SpotifyPathfinderMetadataClient>();
              return new DeezSpoTag.Integrations.Spotify.SpotifyPlaylistWriteClient(
                  sp.GetRequiredService<IHttpClientFactory>().CreateClient("PlaylistSyncSpotify"),
                  async token =>
                  {
                      DeezSpoTag.Web.Services.SpotifyPathfinderMetadataClient.SpotifyWebPlayerSession? session =
                          await pathfinder.TryGetWebPlayerSessionAsync(token);
                      return session is null
                          ? null
                          : new DeezSpoTag.Integrations.Spotify.SpotifyPlaylistWriteClient.SpotifyWebPlayerSession(
                              session.AccessToken,
                              session.ClientToken,
                              session.ClientVersion);
                  }, sp.GetRequiredService<IConfiguration>());
          });
          services.AddSingleton<IPlaylistSyncTarget>(sp =>
              new DeezSpoTag.Integrations.Spotify.SpotifyPlaylistSyncTarget(
                  sp.GetRequiredService<DeezSpoTag.Integrations.Spotify.SpotifyPlaylistWriteClient>(),
                  sp.GetRequiredService<DeezSpoTag.Web.Services.PlatformSyncConnectionProvider>()
                      .GetSpotifyAsync));
          services.AddSingleton<IPlaylistSyncTarget>(sp =>
              new DeezSpoTag.Integrations.Deezer.DeezerPlaylistSyncTarget(
                  new DeezSpoTag.Integrations.TargetApiTransport(
                      sp.GetRequiredService<IHttpClientFactory>().CreateClient("PlaylistSyncDeezer")),
                  sp.GetRequiredService<DeezSpoTag.Web.Services.PlatformSyncConnectionProvider>()
                      .GetDeezerAsync));
          services.AddSingleton<IPlaylistSyncTarget>(sp =>
              new DeezSpoTag.Integrations.Qobuz.QobuzPlaylistSyncTarget(
                  new DeezSpoTag.Integrations.TargetApiTransport(
                      sp.GetRequiredService<IHttpClientFactory>().CreateClient("PlaylistSyncQobuz")),
                  sp.GetRequiredService<DeezSpoTag.Web.Services.PlatformSyncConnectionProvider>()
                      .GetQobuzAsync));
          // One TIDAL transport, shared by the destination and the catalog reader. The rule is one
          // pacer PER PLATFORM because a provider's rate limit is per account, and two pacers on
          // one account would each behave as if it had the whole budget to itself.
          services.AddSingleton<DeezSpoTag.Integrations.TargetApiTransport>(sp =>
              new DeezSpoTag.Integrations.TargetApiTransport(
                  sp.GetRequiredService<IHttpClientFactory>().CreateClient("PlaylistSyncTidal")));
          services.AddSingleton<DeezSpoTag.Integrations.Tidal.TidalCatalogClient>(sp =>
              new DeezSpoTag.Integrations.Tidal.TidalCatalogClient(
                  sp.GetRequiredService<DeezSpoTag.Integrations.TargetApiTransport>(),
                  async token =>
                  {
                      var provider = sp.GetRequiredService<DeezSpoTag.Integrations.Tidal.ITidalAccessTokenProvider>();
                      try
                      {
                          var accessToken = await provider.GetCatalogAccessTokenAsync(token);
                          return string.IsNullOrWhiteSpace(accessToken) ? null : new DeezSpoTag.Integrations.Tidal.TidalTargetCredentials(
                              accessToken, await provider.GetCountryCodeAsync(token));
                      }
                      catch (OperationCanceledException) { throw; }
                      catch (Exception ex) when (DeezSpoTag.Core.Diagnostics.ExpectedExceptionPolicy.IsRecoverable(ex))
                      {
                          sp.GetRequiredService<ILogger<DeezSpoTag.Integrations.Tidal.TidalCatalogClient>>()
                              .LogWarning("Tidal catalog application authentication is unavailable ({FailureType}).", ex.GetType().Name);
                          return null;
                      }
                  },
                  refreshRejectedToken: (rejectedToken, token) => sp.GetRequiredService<DeezSpoTag.Integrations.Tidal.ITidalAccessTokenProvider>()
                      .RefreshRejectedTokenAsync(rejectedToken, token)));
          services.AddSingleton<IPlaylistSyncTarget>(sp =>
              new DeezSpoTag.Integrations.Tidal.TidalPlaylistSyncTarget(
                  sp.GetRequiredService<DeezSpoTag.Integrations.TargetApiTransport>(),
                  sp.GetRequiredService<DeezSpoTag.Web.Services.PlatformSyncConnectionProvider>()
                      .GetTidalAsync));
          services.AddSingleton<IPlaylistSyncTarget>(sp =>
              new DeezSpoTag.Integrations.Apple.AppleMusicPlaylistSyncTarget(
                  new DeezSpoTag.Integrations.TargetApiTransport(
                      sp.GetRequiredService<IHttpClientFactory>().CreateClient("PlaylistSyncAppleMusic")),
                  sp.GetRequiredService<DeezSpoTag.Web.Services.PlatformSyncConnectionProvider>()
                      .GetAppleAsync));
          services.AddSingleton<PlaylistSyncLinkService>(sp => new PlaylistSyncLinkService(
              sp.GetRequiredService<PlaylistSyncEngine>(),
              sp.GetRequiredService<PlaylistSyncReconciler>(),
              sp.GetRequiredService<LibraryRepository>()));
          services.AddSingleton<PlaylistSyncTargetRegistry>();
          services.AddSingleton<DeezSpoTag.Web.Services.PlaylistSyncEngine>(sp =>
          {
              var registry = sp.GetRequiredService<PlaylistSyncTargetRegistry>();
              var library = sp.GetRequiredService<LibraryRepository>();

              // The engine resolves a destination's bound playlist id from the sync link, so a
              // repeat pass reuses the playlist an earlier one created.
              Task<string?> ReadBoundPlaylistAsync(
                  string service,
                  DeezSpoTag.Web.Services.PlaylistSyncBinding binding,
                  CancellationToken ct)
                  => library.GetPlaylistSyncTargetPlaylistIdAsync(
                      binding.SourceService, binding.SourcePlaylistId, service, ct);

              return new DeezSpoTag.Web.Services.PlaylistSyncEngine(
                  registry,
                  ReadBoundPlaylistAsync,
                  (service, binding, playlistId, ct) =>
                      library.UpdatePlaylistWatchTargetPlaylistIdAsync(
                          binding.SourceService, binding.SourcePlaylistId, service, playlistId, ct),
                  // The last entry count this app recorded for a destination playlist. A live
                  // read that returns far fewer is a broken read, not a real deletion.
                  async (service, playlistId, ct) =>
                  {
                      // The repository answers 0 for "never recorded"; the engine treats null as
                      // "no baseline to compare against", which is the same state.
                      var recorded = await library.GetPlaylistWatchTargetCountAsync(service, playlistId, ct);
                      return recorded > 0 ? recorded : (int?)null;
                  });
          });
        services.AddHttpClient<DeezSpoTag.Integrations.Discogs.DiscogsApiClient>();
        services.AddHttpClient<DeezSpoTag.Web.Services.Updates.GitHubReleaseClient>(client =>
            client.Timeout = TimeSpan.FromSeconds(20));
        services.AddSignalR();
        services.AddDeezSpoTagQueue();
        services.AddSingleton<DeezSpoTag.Services.Download.Shared.DeezSpoTagQueueBackgroundService>();
        AddDeferredHostedService<DeezSpoTag.Services.Download.Shared.DeezSpoTagQueueBackgroundService>(
            services,
            StartupWorkerCategory.Deferred,
            "Queue recovery and queue processor polling after HTTP readiness.");
        AddDeferredHostedService<DeezSpoTag.Services.Download.Shared.PostDownloadTaskScheduler>(
            services,
            StartupWorkerCategory.Deferred,
            "Post-download work queue after HTTP readiness.");
        // One shared identity-preparation lifecycle: five-track lookahead for the queue and the
        // injectable coordinator concurrent consumers join. It runs independently of the single
        // audio worker and never downloads.
        services.AddSingleton<DeezSpoTag.Web.Services.QueueIdentityPreparationService>();
        // The injectable coordinator is the same hosted instance, so dispatch joins the
        // background flights instead of running a competing matrix pass.
        services.AddSingleton<DeezSpoTag.Web.Services.IQueueIdentityPreparationCoordinator>(
            provider => provider.GetRequiredService<DeezSpoTag.Web.Services.QueueIdentityPreparationService>());
        services.AddSingleton<DeezSpoTag.Web.Services.IQueueIdentityPreparationRequestSource,
            DeezSpoTag.Web.Services.QueueIdentityPreparationRequestSource>();
        AddDeferredHostedService<DeezSpoTag.Web.Services.QueueIdentityPreparationService>(
            services,
            StartupWorkerCategory.Deferred,
            "Queue identity preparation after HTTP readiness.");
    }

    static void ConfigureIdentityServices(IServiceCollection services, string identityConnectionString)
    {
        services.AddDbContext<AppIdentityDbContext>(options => options.UseSqlite(identityConnectionString));
        services.AddHttpContextAccessor();
        services.AddDefaultIdentity<AppUser>(options =>
            {
                options.SignIn.RequireConfirmedAccount = false;
                options.Password.RequireDigit = true;
                options.Password.RequireLowercase = true;
                options.Password.RequireNonAlphanumeric = true;
                options.Password.RequireUppercase = true;
                options.Password.RequiredLength = 12;
                options.Password.RequiredUniqueChars = 2;
                options.Lockout.AllowedForNewUsers = true;
                options.Lockout.MaxFailedAccessAttempts = 5;
                options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
            })
            .AddEntityFrameworkStores<AppIdentityDbContext>();
        services.ConfigureApplicationCookie(options =>
        {
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = Microsoft.AspNetCore.Http.SameSiteMode.Lax;
            options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
            options.Events ??= new Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationEvents();
            options.Events.OnRedirectToLogin = context => HandleCookieRedirectAsync(context, StatusCodes.Status401Unauthorized);
            options.Events.OnRedirectToAccessDenied = context => HandleCookieRedirectAsync(context, StatusCodes.Status403Forbidden);
            options.Events.OnValidatePrincipal = ValidateIdentityPrincipalAsync;
        });
        services.AddAuthorizationBuilder()
            .SetFallbackPolicy(new AuthorizationPolicyBuilder()
                .RequireAuthenticatedUser()
                .Build());
    }

    static Task HandleCookieRedirectAsync(
        Microsoft.AspNetCore.Authentication.RedirectContext<Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationOptions> context,
        int statusCode)
    {
        if (context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase)
            || context.Request.Path.StartsWithSegments("/deezerQueueHub", StringComparison.OrdinalIgnoreCase)
            || context.Request.Path.StartsWithSegments("/activitiesHub", StringComparison.OrdinalIgnoreCase)
            || context.Request.Path.StartsWithSegments("/crossDeviceSyncHub", StringComparison.OrdinalIgnoreCase)
            || context.Request.Path.StartsWithSegments("/hubs/soulseek", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = statusCode;
            return Task.CompletedTask;
        }

        context.Response.Redirect(context.RedirectUri);
        return Task.CompletedTask;
    }

    static async Task ValidateIdentityPrincipalAsync(Microsoft.AspNetCore.Authentication.Cookies.CookieValidatePrincipalContext context)
    {
        if (context.Principal is null)
        {
            return;
        }

        var userManager = context.HttpContext.RequestServices.GetRequiredService<UserManager<AppUser>>();
        var signInManager = context.HttpContext.RequestServices.GetRequiredService<SignInManager<AppUser>>();
        var logger = context.HttpContext.RequestServices.GetRequiredService<ILogger<Program>>();
        var userIdRaw = userManager.GetUserId(context.Principal);
        var claimUserId = context.Principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userIdRaw) && !string.IsNullOrWhiteSpace(claimUserId))
        {
            userIdRaw = claimUserId;
        }

        var userIdNormalized = userIdRaw?.Trim().Trim('{', '}');
        var userName = context.Principal.FindFirstValue(ClaimTypes.Name);
        var userNameNormalized = userName?.Trim().ToUpperInvariant();
        var user = await userManager.GetUserAsync(context.Principal);
        if (user is null)
        {
            user = await TryResolvePrincipalUserAsync(userManager, userIdNormalized, userName, userNameNormalized);
            if (user is not null)
            {
                var refreshedPrincipal = await signInManager.CreateUserPrincipalAsync(user);
                context.ReplacePrincipal(refreshedPrincipal);
                context.ShouldRenew = true;
            }
        }

        if (user is null)
        {
            logger.LogWarning(
                "Auth cookie rejected: user not found. userId={UserId} userName={UserName}",
                userIdNormalized ?? MissingValue,
                userName ?? MissingValue);
            await RejectAndSignOutAsync(context);
            return;
        }

        if (await userManager.IsLockedOutAsync(user))
        {
            logger.LogWarning(
                "Auth cookie rejected: locked out user {UserName} ({UserId}).",
                user.UserName ?? UnknownValue,
                user.Id);
            await RejectAndSignOutAsync(context);
        }
    }

    static async Task<AppUser?> TryResolvePrincipalUserAsync(
        UserManager<AppUser> userManager,
        string? userIdNormalized,
        string? userName,
        string? userNameNormalized)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(userIdNormalized))
            {
                var byId = await userManager.FindByIdAsync(userIdNormalized);
                if (byId != null)
                {
                    return byId;
                }
            }

            if (!string.IsNullOrWhiteSpace(userName))
            {
                var byName = await userManager.FindByNameAsync(userName);
                if (byName != null)
                {
                    return byName;
                }
            }

            if (!string.IsNullOrWhiteSpace(userNameNormalized))
            {
                return await userManager.Users.FirstOrDefaultAsync(u => u.NormalizedUserName == userNameNormalized);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Best-effort only.
        }

        return null;
    }

    static async Task RejectAndSignOutAsync(Microsoft.AspNetCore.Authentication.Cookies.CookieValidatePrincipalContext context)
    {
        context.RejectPrincipal();
        await context.HttpContext.SignOutAsync(IdentityConstants.ApplicationScheme);
    }

    static void LogBuildDetails(WebApplication app)
    {
        var entryAssembly = typeof(Program).Assembly;
        var displayVersion = app.Services.GetRequiredService<DeezSpoTag.Web.Services.AppVersionInfo>().CurrentVersion;
        var assemblyLocation = entryAssembly.Location;
        var buildTimestamp = (!string.IsNullOrWhiteSpace(assemblyLocation) && File.Exists(assemblyLocation))
            ? File.GetLastWriteTimeUtc(assemblyLocation).ToString("yyyy-MM-dd HH:mm:ss 'UTC'")
            : UnknownValue;
        if (app.Logger.IsEnabled(LogLevel.Information))
        {
            app.Logger.LogInformation("DeezSpoTag.Web build: {Configuration} ({AssemblyVersion}) built {BuildTimestamp}",
#if DEBUG
                "Debug",
#else
            "Release",
#endif
                displayVersion,
                buildTimestamp);
        }
    }

    static void ConfigurePipeline(WebApplication app, IConfiguration configuration)
    {
        if (!app.Environment.IsDevelopment())
        {
            app.UseExceptionHandler("/Home/Error");
            app.UseHsts();
        }

        var enableHttpsRedirect = configuration.GetValue<bool?>("Web:EnableHttpsRedirection")
            ?? !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_HTTPS_PORT"));
        if (enableHttpsRedirect)
        {
            app.UseHttpsRedirection();
        }

        app.UseResponseCompression();
        ConfigureSecurityHeadersMiddleware(app);
        ConfigureStaticFiles(app);
        app.UseRouting();
        app.UseRateLimiter();
        app.UseAuthentication();
        ConfigureCsrfCookieMiddleware(app);
        ConfigureApiTokenMiddleware(app);
        app.UseAuthorization();
        ConfigureApiAntiforgeryMiddleware(app);
        ConfigureLoginStatusCodePages(app);
        ConfigurePasswordChangeMiddleware(app);
        ConfigureIdentityRouteGuardsMiddleware(app);
    }

    static void ConfigureSecurityHeadersMiddleware(WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            context.Response.OnStarting(() =>
            {
                if (ShouldIssueBrowserCacheResetHeader(context))
                {
                    context.Response.Headers.TryAdd("Clear-Site-Data", "\"cache\"");
                    context.Response.Cookies.Append(
                        BrowserCacheResetCookieName,
                        "1",
                        new CookieOptions
                        {
                            HttpOnly = true,
                            IsEssential = true,
                            SameSite = Microsoft.AspNetCore.Http.SameSiteMode.Lax,
                            Secure = true,
                            Expires = DateTimeOffset.UtcNow.AddYears(1)
                        });
                }

                context.Response.Headers[HeaderNames.CacheControl] = "no-store, no-cache, max-age=0, must-revalidate";
                context.Response.Headers[HeaderNames.Pragma] = "no-cache";
                context.Response.Headers[HeaderNames.Expires] = "0";
                context.Response.Headers.TryAdd("X-Frame-Options", "DENY");
                context.Response.Headers.XContentTypeOptions = "nosniff";
                context.Response.Headers.TryAdd("Referrer-Policy", "strict-origin-when-cross-origin");
                context.Response.Headers.TryAdd(
                    "Content-Security-Policy",
                    "default-src 'self'; base-uri 'self'; frame-ancestors 'none'; object-src 'none'; form-action 'self'; " +
                    "img-src 'self' data: blob: https:; media-src 'self' data: blob: https:; font-src 'self' data: https:; " +
                    "style-src 'self' 'unsafe-inline' https:; script-src 'self' 'unsafe-inline' 'unsafe-eval' https://cdn.jsdelivr.net https://code.jquery.com https://cdnjs.cloudflare.com; connect-src 'self' https: ws: wss:;");
                return Task.CompletedTask;
            });
            await next();
        });
    }

    static bool ShouldIssueBrowserCacheResetHeader(HttpContext context)
    {
        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
        {
            return false;
        }

        if (context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (context.Request.Cookies.ContainsKey(BrowserCacheResetCookieName))
        {
            return false;
        }

        var accept = context.Request.Headers.Accept.ToString();
        return accept.Contains("text/html", StringComparison.OrdinalIgnoreCase);
    }

    static void ConfigureStaticFiles(WebApplication app)
    {
        var manifestTemplate = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(
            Path.Join(app.Environment.WebRootPath, "manifest.webmanifest")))!;
        app.Use(async (context, next) =>
        {
            if (context.Request.Path != "/manifest.webmanifest"
                || (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method)))
            {
                await next();
                return;
            }

            // Desktop installed-app detection requires an absolute manifest ID.
            // Resolve it for this request so installations on any NAS host can be found.
            var manifest = manifestTemplate.DeepClone();
            var applicationId = Microsoft.AspNetCore.Http.Extensions.UriHelper.BuildAbsolute(
                context.Request.Scheme, context.Request.Host, path: new PathString("/"));
            var browserOrigin = context.Request.Query["origin"].ToString();
            if (Uri.TryCreate(browserOrigin, UriKind.Absolute, out var origin)
                && (origin.Scheme == Uri.UriSchemeHttp || origin.Scheme == Uri.UriSchemeHttps)
                && origin.AbsolutePath == "/" && string.IsNullOrEmpty(origin.UserInfo)
                && string.IsNullOrEmpty(origin.Query) && string.IsNullOrEmpty(origin.Fragment))
            {
                // The browser sees the public origin even when a NAS proxy terminates TLS.
                applicationId = origin.GetLeftPart(UriPartial.Authority) + "/";
            }
            var relatedApplications = (System.Text.Json.Nodes.JsonArray)manifest["related_applications"]!;
            relatedApplications[0]!["id"] = applicationId;
            if (!string.IsNullOrEmpty(browserOrigin))
            {
                // Keep the original manifest URL detectable for existing installations,
                // alongside the URL used by new installations behind a proxy.
                var currentApplication = relatedApplications[0]!.DeepClone();
                currentApplication["url"] = context.Request.Path + context.Request.QueryString;
                relatedApplications.Add(currentApplication);
            }
            context.Response.ContentType = "application/manifest+json";
            context.Response.Headers[HeaderNames.CacheControl] = "no-store, no-cache, max-age=0, must-revalidate";
            context.Response.Headers[HeaderNames.Pragma] = "no-cache";
            context.Response.Headers[HeaderNames.Expires] = "0";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            if (!HttpMethods.IsHead(context.Request.Method))
            {
                await context.Response.WriteAsync(manifest.ToJsonString(), context.RequestAborted);
            }
        });

        var contentTypeProvider = new FileExtensionContentTypeProvider();
        contentTypeProvider.Mappings[".webmanifest"] = "application/manifest+json";
        app.UseStaticFiles(new StaticFileOptions
        {
            ContentTypeProvider = contentTypeProvider,
            OnPrepareResponse = context =>
            {
                context.Context.Response.Headers[HeaderNames.CacheControl] = "no-store, no-cache, max-age=0, must-revalidate";
                context.Context.Response.Headers[HeaderNames.Pragma] = "no-cache";
                context.Context.Response.Headers[HeaderNames.Expires] = "0";
                context.Context.Response.Headers.XContentTypeOptions = "nosniff";
            }
        });
    }

    static void ConfigureCsrfCookieMiddleware(WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            if (HttpMethods.IsGet(context.Request.Method)
                && !context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase))
            {
                var antiforgery = context.RequestServices.GetRequiredService<IAntiforgery>();
                antiforgery.GetAndStoreTokens(context);
            }

            await next();
        });
    }

    static void ConfigureApiTokenMiddleware(WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            if (ShouldAttemptApiTokenAuth(context))
            {
                if (!IsApiTokenScopeAllowed(context))
                {
                    await next();
                    return;
                }

                TryAuthenticateApiToken(context);
            }

            await next();
        });
    }

    static bool ShouldAttemptApiTokenAuth(HttpContext context)
    {
        if (context.User?.Identity?.IsAuthenticated == true)
        {
            return false;
        }

        var path = context.Request.Path.Value ?? string.Empty;
        if (!path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var bearer = context.Request.Headers.Authorization.ToString();
        return bearer.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase);
    }

    static bool IsApiTokenScopeAllowed(HttpContext context)
    {
        var allowRemoteApiToken = IsTrue(Environment.GetEnvironmentVariable("DEEZSPOTAG_ALLOW_REMOTE_API_TOKEN"));
        return allowRemoteApiToken
            || DeezSpoTag.Web.Controllers.Api.LocalApiAccess.IsTrustedLocal(context.Connection.RemoteIpAddress);
    }

    static void TryAuthenticateApiToken(HttpContext context)
    {
        var bearer = context.Request.Headers.Authorization.ToString();
        var token = bearer["Bearer ".Length..].Trim();
        var settingsService = context.RequestServices.GetService<DeezSpoTag.Services.Settings.DeezSpoTagSettingsService>();
        var configured = settingsService?.LoadSettings().ApiToken
                         ?? Environment.GetEnvironmentVariable("DEEZSPOTAG_API_TOKEN");
        if (string.IsNullOrWhiteSpace(configured))
        {
            return;
        }

        var tokenBytes = Encoding.UTF8.GetBytes(token);
        var configuredBytes = Encoding.UTF8.GetBytes(configured);
        if (tokenBytes.Length != configuredBytes.Length
            || !CryptographicOperations.FixedTimeEquals(tokenBytes, configuredBytes))
        {
            return;
        }

        var identity = new ClaimsIdentity("ApiToken");
        identity.AddClaim(new Claim(ClaimTypes.Name, "api-token"));
        context.User = new ClaimsPrincipal(identity);
    }

    static void ConfigureApiAntiforgeryMiddleware(WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase)
                && context.User?.Identity?.IsAuthenticated == true
                && !string.Equals(context.User.Identity.AuthenticationType, "ApiToken", StringComparison.Ordinal)
                && !HttpMethods.IsGet(context.Request.Method)
                && !HttpMethods.IsHead(context.Request.Method)
                && !HttpMethods.IsOptions(context.Request.Method)
                && !HttpMethods.IsTrace(context.Request.Method))
            {
                var antiforgery = context.RequestServices.GetRequiredService<IAntiforgery>();
                try
                {
                    await antiforgery.ValidateRequestAsync(context);
                }
                catch (AntiforgeryValidationException)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await context.Response.WriteAsJsonAsync(new { error = "Invalid anti-forgery token." });
                    return;
                }
            }

            await next();
        });
    }

    static void ConfigureLoginStatusCodePages(WebApplication app)
    {
        app.UseStatusCodePages(context =>
        {
            var http = context.HttpContext;
            if (http.Response.StatusCode != StatusCodes.Status400BadRequest
                || !HttpMethods.IsPost(http.Request.Method)
                || !http.Request.Path.StartsWithSegments("/Identity/Account/Login", StringComparison.OrdinalIgnoreCase)
                || http.Response.HasStarted)
            {
                return Task.CompletedTask;
            }

            var targetUrl = QueryHelpers.AddQueryString("/Identity/Account/Login", "csrfError", "1");
            http.Response.Redirect(targetUrl);
            return Task.CompletedTask;
        });
    }

    static void ConfigurePasswordChangeMiddleware(WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            if (context.User?.Identity?.IsAuthenticated == true
                && context.User.HasClaim("must_change_password", "true"))
            {
                var path = context.Request.Path.Value ?? string.Empty;
                if (path.StartsWith("/api/account/change-credentials", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith("/Identity/Account/Logout", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith("/Identity/Account/Login", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith("/css/", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith("/js/", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith("/images/", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith("/favicon", StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith("/sw.js", StringComparison.OrdinalIgnoreCase))
                {
                    await next();
                    return;
                }

                if (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await context.Response.WriteAsJsonAsync(new { message = "Password change required." });
                    return;
                }
            }

            await next();
        });
    }

    static void ConfigureIdentityRouteGuardsMiddleware(WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            var path = context.Request.Path.Value ?? string.Empty;
            if (path.StartsWith("/Identity/Account/Register", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("/Identity/Account/RegisterConfirmation", StringComparison.OrdinalIgnoreCase))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            if (path.StartsWith("/Identity/Account/Manage", StringComparison.OrdinalIgnoreCase))
            {
                context.Response.Redirect("/");
                return;
            }

            await next();
        });
    }

    static void MapApplicationEndpoints(WebApplication app)
    {
        app.MapGet("/health", () => Results.Ok(new
        {
            status = "healthy",
            timestampUtc = DateTimeOffset.UtcNow
        })).AllowAnonymous();
        app.MapGet("/api/runtime/startup", (
            DeezSpoTag.Web.Services.StartupStateService startupState,
            BackgroundWorkCoordinator coordinator) =>
        {
            var snapshot = startupState.GetSnapshot(coordinator);
            return Results.Ok(new
            {
                startupPhase = snapshot.Phase,
                elapsedSeconds = Math.Round(snapshot.Elapsed.TotalSeconds, 3),
                backgroundGraceActive = snapshot.BackgroundWork.StartupGraceActive,
                workersReleased = snapshot.BackgroundWork.BackgroundWorkersReleasedAtUtc.HasValue,
                applicationStartedAtUtc = snapshot.BackgroundWork.ApplicationStartedAtUtc,
                backgroundWorkersReleasedAtUtc = snapshot.BackgroundWork.BackgroundWorkersReleasedAtUtc,
                degradedWorkers = snapshot.BackgroundWork.LibraryWatchersDegraded
                    ? new object[]
                    {
                        new
                        {
                            name = "library-realtime-watchers",
                            reason = snapshot.BackgroundWork.LibraryWatchersDegradedReason
                        }
                    }
                    : Array.Empty<object>(),
                checkpoints = snapshot.Checkpoints.Select(checkpoint => new
                {
                    name = checkpoint.Name,
                    timestampUtc = checkpoint.TimestampUtc,
                    elapsedSeconds = Math.Round(checkpoint.Elapsed.TotalSeconds, 3)
                }),
                workers = app.Services
                    .GetRequiredService<DeezSpoTag.Web.Services.StartupWorkerRegistry>()
                    .GetWorkers()
            });
        }).RequireAuthorization();
        app.MapControllers().RequireRateLimiting("DefaultApi");
        app.MapRazorPages();
        app.MapHub<DeezSpoTag.Web.Hubs.DeezerQueueHub>("/deezerQueueHub");
        app.MapHub<DeezSpoTag.Web.Hubs.ActivitiesHub>("/activitiesHub");
        app.MapHub<DeezSpoTag.Web.Hubs.CrossDeviceSyncHub>("/crossDeviceSyncHub");
app.MapHub<DeezSpoTag.Web.Hubs.SoulseekHub>("/hubs/soulseek");
        app.MapControllerRoute(
            name: "default",
            pattern: "{controller=Home}/{action=Index}/{id?}");
    }

    static void LogApplicationStarted(WebApplication app)
    {
        app.Lifetime.ApplicationStarted.Register(() =>
        {
            var startupState = app.Services.GetRequiredService<DeezSpoTag.Web.Services.StartupStateService>();
            var coordinator = app.Services.GetRequiredService<BackgroundWorkCoordinator>();
            RecordStartupCheckpoint(startupState, app.Logger, "http ready");
            coordinator.MarkApplicationStarted();
            _ = RecordBackgroundWorkersReleasedAsync(startupState, coordinator, app.Logger);
            Console.WriteLine("🚀 DeezSpoTag is running!");
            Console.WriteLine("🌐 Access the application at: http://localhost:8668");
        });
    }

    static async Task RecordBackgroundWorkersReleasedAsync(
        DeezSpoTag.Web.Services.StartupStateService startupState,
        BackgroundWorkCoordinator coordinator,
        ILogger logger)
    {
        await coordinator.WaitForStartupGraceAsync(CancellationToken.None);
        RecordStartupCheckpoint(startupState, logger, "background workers released");
    }

    static void RecordStartupCheckpoint(
        DeezSpoTag.Web.Services.StartupStateService startupState,
        ILogger? logger,
        string name)
    {
        startupState.Checkpoint(name);
        if (logger is null)
        {
            Console.WriteLine($"startup: {name}");
            return;
        }

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("startup: {StartupCheckpoint}", name);
        }
    }

    static void AddDeferredHostedService<TService>(
        IServiceCollection services,
        DeezSpoTag.Web.Services.StartupWorkerCategory category,
        string description)
        where TService : class, IHostedService
    {
        RegisterStartupWorker<TService>(services, category, description);
        services.AddSingleton<IHostedService, DeezSpoTag.Web.Services.DeferredHostedService<TService>>();
    }

    static void RegisterStartupWorker<TService>(
        IServiceCollection services,
        DeezSpoTag.Web.Services.StartupWorkerCategory category,
        string description)
    {
        var serviceType = typeof(TService);
        services.AddSingleton(new DeezSpoTag.Web.Services.StartupWorkerDescriptor(
            serviceType.FullName ?? serviceType.Name,
            serviceType.Name,
            category.ToString(),
            description));
    }

    static bool IsTrue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return value.Equals("1", StringComparison.OrdinalIgnoreCase)
            || value.Equals("true", StringComparison.OrdinalIgnoreCase)
            || value.Equals("yes", StringComparison.OrdinalIgnoreCase);
    }

    static void RegisterApplicationServices(IServiceCollection services, IConfiguration configuration)
    {
        RegisterAutoTagServices(services);
        RegisterCoreApplicationServices(services, configuration);
        RegisterDeezerServices(services, configuration);

        services.AddDeezSpoTagServices();
        services.AddDownloadEngine();
        // Soulseek: the engine's own services are registered by AddDeezSpoTagQueue, alongside the processor
        // that needs them, so every host can resolve the graph. What belongs to the web tier is only the two
        // pieces that depend on web types: the encrypted credential store and the hub-backed progress
        // publisher.
        //
        // These MUST stay below AddDownloadEngine(). That call reaches AddDeezSpoTagQueue a second time,
        // which re-registers AddSoulseekDownloadEngine's null defaults for both service types, and the last
        // registration wins. Registering the overrides in a helper that runs before this line therefore
        // leaves the services layer holding the null objects: the connection probe then reports
        // "notconfigured" for a valid saved instance, no reconnect is attempted, and no search update is
        // ever published. Keeping the overrides here, in the same method as the shared call and after it,
        // is what makes them win. SoulseekEngineRegistrationTest pins that ordering.
        //
        // There is no Soulseek feature flag. No other download engine has one, so Soulseek is switched off the
        // same way as the rest: not selected as a source, or cleared in the custom engine order.
        services.AddSingleton<DeezSpoTag.Services.Download.Soulseek.ISoulseekCredentialProvider, DeezSpoTag.Web.Services.PlatformAuthSoulseekCredentialProvider>();
        services.AddSingleton<DeezSpoTag.Web.Services.SoulseekRealtimeService>();
        services.AddSingleton<DeezSpoTag.Services.Download.Soulseek.ISoulseekRealtimePublisher>(
            sp => sp.GetRequiredService<DeezSpoTag.Web.Services.SoulseekRealtimeService>());

        // SoundCloud: same arrangement and same reason for the ordering. The engine's own services, including
        // the null credential provider, are registered by AddDeezSpoTagQueue above; only the web tier can
        // supply the protected-store-backed provider, so it is registered here where it wins.
        services.AddSingleton<DeezSpoTag.Services.Download.SoundCloud.ISoundCloudCredentialProvider, DeezSpoTag.Web.Services.PlatformAuthSoundCloudCredentialProvider>();

        services.AddSingleton<DeezSpoTag.Services.Download.IActivityLogWriter, DeezSpoTag.Web.Services.ActivityLogWriter>();
        services.AddSingleton<DeezSpoTag.Services.Download.AuthenticatedDeezerService>();
        services.AddSingleton<DeezSpoTag.Web.Services.DeezerLoginCoordinator>();
        services.AddTransient<DeezSpoTag.Web.Services.LoginApiServices>();
        services.AddScoped<DeezSpoTag.Services.Metadata.IMetadataResolver, DeezSpoTag.Web.Services.SpotifyMetadataResolver>();
        services.AddSingleton<DeezSpoTag.Web.Services.AppleMusicAccountService>();
        AddDeferredHostedService<DeezSpoTag.Web.Services.AppleMusicAccountService>(
            services,
            StartupWorkerCategory.Deferred,
            "Apple Music account lifecycle after HTTP readiness.");
        services.AddSingleton<DeezSpoTag.Services.Download.Apple.IAppleAccountStatusProvider>(
            sp => sp.GetRequiredService<DeezSpoTag.Web.Services.AppleMusicAccountService>());
        services.AddSingleton<ILoginStorageService, LoginStorageService>();
        services.AddHostedService<DeezSpoTag.Web.Services.DeezerConnectionStateNotifier>();
        RegisterStartupWorker<StartupLoginService>(
            services,
            StartupWorkerCategory.Deferred,
            "Saved Deezer ARL login after HTTP readiness with a hard timeout.");
        services.AddHostedService<StartupLoginService>();
        services.AddSingleton<DeezSpoTag.Services.Download.Shared.Models.IDeezSpoTagListener, DeezSpoTag.Web.Services.SignalRDeezSpoTagListener>();
        services.AddSingleton<DeezSpoTag.Web.Services.ActivitiesRealtimeService>();
    }

    static void RegisterAutoTagServices(IServiceCollection services)
    {
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTagService.AutoTagServiceCollaborators>(sp =>
            new DeezSpoTag.Web.Services.AutoTagService.AutoTagServiceCollaborators
            {
                Configuration = sp.GetRequiredService<IConfiguration>(),
                ActivityLog = sp.GetRequiredService<DeezSpoTag.Web.Services.LibraryConfigStore>(),
                MetadataService = sp.GetRequiredService<DeezSpoTag.Web.Services.AutoTagMetadataService>(),
                AutoTagRunner = sp.GetRequiredService<DeezSpoTag.Web.Services.AutoTag.IAutoTagRunner>(),
                LibraryOrganizer = sp.GetRequiredService<DeezSpoTag.Web.Services.AutoTagLibraryOrganizer>(),
                DownloadMoveService = sp.GetRequiredService<DeezSpoTag.Web.Services.AutoTagDownloadMoveService>(),
                QueueRepository = sp.GetRequiredService<DeezSpoTag.Services.Download.Queue.DownloadQueueRepository>(),
                QuickTagService = sp.GetRequiredService<DeezSpoTag.Web.Services.QuickTagService>(),
                PlatformAuthService = sp.GetRequiredService<DeezSpoTag.Web.Services.PlatformAuthService>(),
                PlexApiClient = sp.GetRequiredService<DeezSpoTag.Integrations.Plex.PlexApiClient>(),
                SettingsService = sp.GetRequiredService<DeezSpoTag.Services.Settings.DeezSpoTagSettingsService>(),
                LibraryRepository = sp.GetRequiredService<DeezSpoTag.Services.Library.LibraryRepository>(),
                KnownFileIngestionService = sp.GetRequiredService<DeezSpoTag.Web.Services.KnownLibraryFileIngestionService>(),
                LibraryScanRunner = sp.GetRequiredService<DeezSpoTag.Web.Services.LibraryScanRunner>(),
                QualityScannerService = sp.GetRequiredService<DeezSpoTag.Web.Services.QualityScannerService>(),
                DuplicateCleanerService = sp.GetRequiredService<DeezSpoTag.Web.Services.DuplicateCleanerService>(),
                LyricsRefreshQueueService = sp.GetRequiredService<DeezSpoTag.Web.Services.LyricsRefreshQueueService>(),
                ArtistImageQueueService = sp.GetRequiredService<DeezSpoTag.Web.Services.LibraryArtistImageQueueService>(),
                CoverMaintenanceService = sp.GetRequiredService<DeezSpoTag.Web.Services.CoverPort.CoverLibraryMaintenanceService>(),
                ProfileResolutionService = sp.GetRequiredService<DeezSpoTag.Web.Services.AutoTagProfileResolutionService>(),
                MediaServerRefreshService = sp.GetRequiredService<DeezSpoTag.Web.Services.MediaServerLibraryRefreshService>(),
                MediaServerRefreshOutboxService = sp.GetRequiredService<DeezSpoTag.Web.Services.MediaServerRefreshOutboxService>(),
                UserPreferencesStore = sp.GetRequiredService<DeezSpoTag.Web.Services.UserPreferencesStore>(),
                ActivitiesRealtime = sp.GetRequiredService<DeezSpoTag.Web.Services.ActivitiesRealtimeService>(),
                DownloadEvents = sp.GetRequiredService<DeezSpoTag.Services.Download.Shared.Models.IDeezSpoTagListener>(),
                Notifications = sp.GetRequiredService<DeezSpoTag.Services.Download.Shared.Models.INotificationSink>(),
                ReviewStore = sp.GetRequiredService<DeezSpoTag.Web.Services.Review.ReviewStore>()
            });
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.LocalAutoTagRunner.LocalAutoTagRunnerCollaborators>(sp =>
            new DeezSpoTag.Web.Services.AutoTag.LocalAutoTagRunner.LocalAutoTagRunnerCollaborators
            {
                Logger = sp.GetRequiredService<ILogger<DeezSpoTag.Web.Services.AutoTag.LocalAutoTagRunner>>(),
                HttpClientFactory = sp.GetRequiredService<IHttpClientFactory>(),
                MusicBrainzMatcher = sp.GetRequiredService<DeezSpoTag.Web.Services.AutoTag.MusicBrainzMatcher>(),
                BeatportMatcher = sp.GetRequiredService<DeezSpoTag.Web.Services.AutoTag.BeatportMatcher>(),
                DiscogsMatcher = sp.GetRequiredService<DeezSpoTag.Web.Services.AutoTag.DiscogsMatcher>(),
                TraxsourceMatcher = sp.GetRequiredService<DeezSpoTag.Web.Services.AutoTag.TraxsourceMatcher>(),
                BandcampMatcher = sp.GetRequiredService<DeezSpoTag.Web.Services.AutoTag.BandcampMatcher>(),
                BpmSupremeMatcher = sp.GetRequiredService<DeezSpoTag.Web.Services.AutoTag.BpmSupremeMatcher>(),
                ItunesMatcher = sp.GetRequiredService<DeezSpoTag.Web.Services.AutoTag.ItunesMatcher>(),
                SpotifyMatcher = sp.GetRequiredService<DeezSpoTag.Web.Services.AutoTag.SpotifyMatcher>(),
                DeezerMatcher = sp.GetRequiredService<DeezSpoTag.Web.Services.AutoTag.DeezerMatcher>(),
                LastFmMatcher = sp.GetRequiredService<DeezSpoTag.Web.Services.AutoTag.LastFmMatcher>(),
                BoomplayMatcher = sp.GetRequiredService<DeezSpoTag.Web.Services.AutoTag.BoomplayMatcher>(),
                AudiomackMatcher = sp.GetRequiredService<DeezSpoTag.Web.Services.AutoTag.AudiomackMatcher>(),
                SoundcloudMatcher = sp.GetRequiredService<DeezSpoTag.Web.Services.AutoTag.SoundcloudMatcher>(),
                ShazamMatcher = sp.GetRequiredService<DeezSpoTag.Web.Services.AutoTag.ShazamMatcher>(),
                ShazamRecognitionService = sp.GetRequiredService<DeezSpoTag.Web.Services.ShazamRecognitionService>(),
                AppleLyricsService = sp.GetRequiredService<DeezSpoTag.Services.Apple.AppleLyricsService>(),
                AppleMusicCatalogService = sp.GetRequiredService<DeezSpoTag.Services.Apple.AppleMusicCatalogService>(),
                DownloadLyricsService = sp.GetRequiredService<DeezSpoTag.Services.Download.Utils.LyricsService>(),
                SettingsService = sp.GetRequiredService<DeezSpoTag.Services.Settings.DeezSpoTagSettingsService>(),
                ServiceScopeFactory = sp.GetRequiredService<IServiceScopeFactory>(),
                TrackIdentityResolver = sp.GetRequiredService<DeezSpoTag.Services.Download.Identity.ITrackIdentityResolver>(),
                PlatformRegistry = sp.GetRequiredService<DeezSpoTag.Web.Services.AutoTag.PortedPlatformRegistry>(),
                ArtistLocationResolver = sp.GetService<DeezSpoTag.Web.Services.ArtistLocation.ArtistLocationResolver>(),
                ArtistPageCache = sp.GetService<DeezSpoTag.Services.Library.ArtistPageCacheRepository>(),
                ArtistLibraryRepository = sp.GetService<DeezSpoTag.Services.Library.LibraryRepository>(),
                AlbumIdentityStorePath = Path.Join(
                    AppDataPaths.GetDataRoot(sp.GetRequiredService<IWebHostEnvironment>()),
                    "autotag",
                    "album-identities.json")
            });
        services.AddSingleton<DeezSpoTag.Web.Services.Review.ReviewStore>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTagService>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTagRunIndexWarmupHostedService>();
        AddDeferredHostedService<DeezSpoTag.Web.Services.AutoTagRunIndexWarmupHostedService>(
            services,
            StartupWorkerCategory.Deferred,
            "AutoTag run history index warmup after HTTP readiness.");
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTagStuckRecoveryHostedService>();
        AddDeferredHostedService<DeezSpoTag.Web.Services.AutoTagStuckRecoveryHostedService>(
            services,
            StartupWorkerCategory.Deferred,
            "AutoTag stuck job recovery after HTTP readiness.");
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.IAutoTagRunner, DeezSpoTag.Web.Services.AutoTag.LocalAutoTagRunner>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTagMetadataService>();
        services.AddSingleton<DeezSpoTag.Web.Services.ShazamRecognitionService>();
        services.AddSingleton<DeezSpoTag.Web.Services.ShazamRelatedRuntimeService>();
        services.AddHostedService(sp => sp.GetRequiredService<DeezSpoTag.Web.Services.ShazamRelatedRuntimeService>());
        services.AddHttpClient<DeezSpoTag.Web.Services.ShazamDiscoveryService>();
        services.AddSingleton<DeezSpoTag.Web.Services.ShazamEnrichmentQueueService>();
        AddDeferredHostedService<DeezSpoTag.Web.Services.ShazamEnrichmentQueueService>(
            services,
            StartupWorkerCategory.Deferred,
            "Shazam live-capture result enrichment after HTTP readiness.");
        services.AddSingleton<DeezSpoTag.Web.Services.ShazamRecognizerProbeHostedService>();
        AddDeferredHostedService<DeezSpoTag.Web.Services.ShazamRecognizerProbeHostedService>(
            services,
            StartupWorkerCategory.Deferred,
            "Shazam recognizer runtime availability probe after HTTP readiness.");
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.IAutoTagPlatform, DeezSpoTag.Web.Services.AutoTag.MusicBrainzPlatform>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.IAutoTagPlatform, DeezSpoTag.Web.Services.AutoTag.ShazamPlatform>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.IAutoTagPlatform, DeezSpoTag.Web.Services.AutoTag.BandcampPlatform>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.IAutoTagPlatform, DeezSpoTag.Web.Services.AutoTag.BpmSupremePlatform>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.IAutoTagPlatform, DeezSpoTag.Web.Services.AutoTag.AudiomackPlatform>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.IAutoTagPlatform, DeezSpoTag.Web.Services.AutoTag.SoundcloudPlatform>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.IAutoTagPlatform, DeezSpoTag.Web.Services.AutoTag.ItunesPlatform>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.IAutoTagPlatform, DeezSpoTag.Web.Services.AutoTag.MusixmatchPlatform>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.IAutoTagPlatform, DeezSpoTag.Web.Services.AutoTag.LrclibPlatform>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.IAutoTagPlatform, DeezSpoTag.Web.Services.AutoTag.YouLyPlusPlatform>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.IAutoTagPlatform, DeezSpoTag.Web.Services.AutoTag.BetterLyricsPlatform>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.IAutoTagPlatform, DeezSpoTag.Web.Services.AutoTag.SpotifyPlatform>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.IAutoTagPlatform, DeezSpoTag.Web.Services.AutoTag.LastFmPlatform>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.IAutoTagPlatform, DeezSpoTag.Web.Services.AutoTag.DeezerPlatform>();
        if (DeezSpoTag.Web.Services.AutoTag.BoomplayAutoTagFeature.Enabled)
        {
            services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.IAutoTagPlatform, DeezSpoTag.Web.Services.AutoTag.BoomplayPlatform>();
        }
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.IAutoTagPlatform, DeezSpoTag.Web.Services.AutoTag.BeatportPlatform>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.IAutoTagPlatform, DeezSpoTag.Web.Services.AutoTag.DiscogsPlatform>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.IAutoTagPlatform, DeezSpoTag.Web.Services.AutoTag.TraxsourcePlatform>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.PortedPlatformRegistry>();
        services.AddHttpClient<DeezSpoTag.Web.Services.AutoTag.MusicBrainzClient>()
            .ConfigurePrimaryHttpMessageHandler(static () => new HttpClientHandler
            {
                SslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13
            });
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.MusicBrainzMatcher>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.AcoustIdFingerprintService>();
        services.AddHttpClient<DeezSpoTag.Web.Services.AutoTag.AcoustIdClient>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.ShazamMatcher>();
        services.AddHttpClient<DeezSpoTag.Web.Services.AutoTag.BandcampClient>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.BandcampMatcher>();
        services.AddHttpClient<DeezSpoTag.Web.Services.AutoTag.BpmSupremeClient>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.BpmSupremeMatcher>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.AudiomackMatcher>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.SoundcloudMatcher>();
        services.AddHttpClient<DeezSpoTag.Web.Services.AutoTag.ItunesClient>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.ItunesMatcher>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.SpotifyClient>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.SpotifyMatcher>();
        services.AddHttpClient<DeezSpoTag.Web.Services.AutoTag.DeezerClient>()
            .ConfigurePrimaryHttpMessageHandler(static () => new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli
            });
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.DeezerMatcher>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.LastFmMatcher>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.BoomplayMatcher>();
        services.AddHttpClient<DeezSpoTag.Web.Services.AutoTag.BeatportTokenService>();
        services.AddHttpClient<DeezSpoTag.Web.Services.AutoTag.BeatportClient>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.BeatportMatcher>();
        services.AddHttpClient<DeezSpoTag.Web.Services.AutoTag.DiscogsClient>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.DiscogsMatcher>();
        services.AddHttpClient<DeezSpoTag.Web.Services.AutoTag.TraxsourceClient>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTag.TraxsourceMatcher>();
        services.AddSingleton<DeezSpoTag.Web.Services.TaggingProfileService>();
        services.AddSingleton<DeezSpoTag.Web.Services.ExternalFileImportService>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTagConfigBuilder>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTagProfileResolutionService>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTagAliasEnhancementLauncher>();
        services.AddSingleton<DeezSpoTag.Web.Services.LibraryAlbumMergeService>();
        services.AddSingleton<DeezSpoTag.Web.Services.DownloadTagSettingsConverter>();
        services.AddSingleton<DeezSpoTag.Services.Download.Shared.IDownloadTagSettingsResolver, DeezSpoTag.Web.Services.DownloadTagSettingsResolver>();
        services.AddSingleton<DeezSpoTag.Web.Services.TagSettingsMigrationService>();
        services.AddSingleton<DeezSpoTag.Web.Services.DownloadVerificationService>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTagDefaultsStore>();
        services.AddSingleton<DeezSpoTag.Web.Services.PublicApiNotificationEligibility>();
        services.AddSingleton<DeezSpoTag.Web.Services.Notifications.NotificationStore>(sp =>
            new DeezSpoTag.Web.Services.Notifications.NotificationStore(
                sp.GetRequiredService<IWebHostEnvironment>(),
                sp.GetRequiredService<ILogger<DeezSpoTag.Web.Services.Notifications.NotificationStore>>(),
                sp.GetService<IDataProtectionProvider>(),
                publicApiSessionEligibility: (slug, token) =>
                    sp.GetRequiredService<DeezSpoTag.Web.Services.PublicApiNotificationEligibility>()
                        .IsEligibleAsync(slug, token)));
        services.AddSingleton<DeezSpoTag.Web.Services.Notifications.NotificationService>(sp =>
            new DeezSpoTag.Web.Services.Notifications.NotificationService(
                sp.GetRequiredService<DeezSpoTag.Web.Services.Notifications.NotificationStore>(),
                sp.GetRequiredService<IHttpClientFactory>(),
                sp.GetRequiredService<DeezSpoTag.Services.Download.Shared.Models.IDeezSpoTagListener>(),
                sp.GetRequiredService<ILogger<DeezSpoTag.Web.Services.Notifications.NotificationService>>(),
                providerOutageProbe: async (slug, token) =>
                {
                    switch (slug)
                    {
                        case "amazon":
                            await sp.GetRequiredService<DeezSpoTag.Integrations.Amazon.IAmazonPublicProviderRegistry>()
                                .CheckEnabledProvidersAsync(token);
                            break;
                        case "qobuz":
                            await sp.GetRequiredService<DeezSpoTag.Integrations.Qobuz.IQobuzPublicProviderRegistry>()
                                .CheckEnabledProvidersAsync(token);
                            break;
                        case "tidal":
                            await sp.GetRequiredService<DeezSpoTag.Integrations.Tidal.ITidalPublicProviderRegistry>()
                                .CheckEnabledProvidersAsync(token);
                            break;
                        case "deezer":
                            await sp.GetRequiredService<DeezSpoTag.Integrations.Deezer.IDeezerPublicProviderRegistry>()
                                .CheckEnabledProvidersAsync(token);
                            break;
                    }
                },
                providerConfirmationReconciler: async token =>
                {
                    await sp.GetRequiredService<DeezSpoTag.Integrations.Amazon.IAmazonPublicProviderRegistry>()
                        .EnsurePendingConfirmationsAsync(token);
                    await sp.GetRequiredService<DeezSpoTag.Integrations.Qobuz.IQobuzPublicProviderRegistry>()
                        .EnsurePendingConfirmationsAsync(token);
                    await sp.GetRequiredService<DeezSpoTag.Integrations.Tidal.ITidalPublicProviderRegistry>()
                        .EnsurePendingConfirmationsAsync(token);
                    await sp.GetRequiredService<DeezSpoTag.Integrations.Deezer.IDeezerPublicProviderRegistry>()
                        .EnsurePendingConfirmationsAsync(token);
                }));
        services.AddHostedService(provider =>
            provider.GetRequiredService<DeezSpoTag.Web.Services.Notifications.NotificationService>());
        services.AddSingleton<DeezSpoTag.Services.Download.Shared.Models.INotificationSink>(provider =>
            provider.GetRequiredService<DeezSpoTag.Web.Services.Notifications.NotificationService>());
        services.AddSingleton<DeezSpoTag.Web.Services.UserPreferencesStore>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTagLibraryOrganizer>();
        services.AddSingleton<DeezSpoTag.Web.Services.WatchlistFinalizationService>();
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTagDownloadMoveService>();
    }

    static void RegisterCoreApplicationServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<DeezSpoTag.Web.Services.AppInstanceIdProvider>();
        services.AddSingleton<DeezSpoTag.Web.Services.PlatformAuthService>();
        services.AddSingleton<DeezSpoTag.Web.Services.SoulseekConnectionService>();
        services.AddScoped<DeezSpoTag.Web.Controllers.Api.PlatformAuthApiDependencies>(sp =>
            new DeezSpoTag.Web.Controllers.Api.PlatformAuthApiDependencies
            {
                AuthService = sp.GetRequiredService<DeezSpoTag.Web.Services.PlatformAuthService>(),
                BoomplayMetadataService = sp.GetRequiredService<DeezSpoTag.Web.Services.BoomplayMetadataService>(),
                DiscogsApiClient = sp.GetRequiredService<DeezSpoTag.Integrations.Discogs.DiscogsApiClient>(),
                PlexApiClient = sp.GetRequiredService<DeezSpoTag.Integrations.Plex.PlexApiClient>(),
                YouTubeDataApiClient = sp.GetRequiredService<DeezSpoTag.Integrations.YouTube.YouTubeDataApiClient>(),
                JellyfinApiClient = sp.GetRequiredService<DeezSpoTag.Integrations.Jellyfin.JellyfinApiClient>(),
                NavidromeApiClient = sp.GetRequiredService<DeezSpoTag.Integrations.Navidrome.NavidromeApiClient>(),
                AppleMusicAccountService = sp.GetRequiredService<DeezSpoTag.Web.Services.AppleMusicAccountService>(),
                QobuzAccountProfileService = sp.GetRequiredService<DeezSpoTag.Web.Services.QobuzAccountProfileService>(),
                AmazonPublicProviderRegistry = sp.GetRequiredService<DeezSpoTag.Integrations.Amazon.IAmazonPublicProviderRegistry>(),
                QobuzPublicProviderRegistry = sp.GetRequiredService<DeezSpoTag.Integrations.Qobuz.IQobuzPublicProviderRegistry>(),
                TidalPublicProviderRegistry = sp.GetRequiredService<DeezSpoTag.Integrations.Tidal.ITidalPublicProviderRegistry>(),
                AmazonDownloadService = sp.GetRequiredService<DeezSpoTag.Services.Download.Amazon.IAmazonDownloadService>(),
                QobuzDownloadService = sp.GetRequiredService<DeezSpoTag.Services.Download.Qobuz.IQobuzDownloadService>(),
                TidalDownloadService = sp.GetRequiredService<DeezSpoTag.Services.Download.Tidal.TidalDownloadService>(),
                TidalAccessTokenProvider = sp.GetRequiredService<DeezSpoTag.Integrations.Tidal.ITidalAccessTokenProvider>(),
                DeezerPublicProviderRegistry = sp.GetRequiredService<DeezSpoTag.Integrations.Deezer.IDeezerPublicProviderRegistry>(),
                DeezerPublicDownloadService = sp.GetRequiredService<DeezSpoTag.Services.Download.Deezer.IDeezerPublicDownloadService>(),
                SoulseekConnectionService = sp.GetRequiredService<DeezSpoTag.Web.Services.SoulseekConnectionService>(),
                SoulseekEligibility = sp.GetService<DeezSpoTag.Services.Download.Soulseek.ISoulseekConnectionService>(),
                SoundCloudClient = sp.GetService<DeezSpoTag.Services.Download.SoundCloud.ISoundCloudClient>(),
                DeezerSessionManager = sp.GetRequiredService<DeezSpoTag.Integrations.Deezer.DeezerSessionManager>(),
                LoginStorage = sp.GetRequiredService<DeezSpoTag.Services.Authentication.ILoginStorageService>(),
                Logger = sp.GetRequiredService<ILogger<DeezSpoTag.Web.Controllers.Api.PlatformAuthApiController>>()
            });
        services.AddSingleton<DeezSpoTag.Integrations.Amazon.IAmazonPublicProviderRegistry>(sp =>
            new DeezSpoTag.Web.Services.AmazonPublicProviderRegistry(
                sp.GetRequiredService<IWebHostEnvironment>(),
                sp.GetRequiredService<IDataProtectionProvider>(),
                sp.GetRequiredService<ILogger<DeezSpoTag.Web.Services.AmazonPublicProviderRegistry>>(),
                sp.GetRequiredService<IHttpClientFactory>(),
                sp.GetRequiredService<DeezSpoTag.Services.Download.Shared.Models.INotificationSink>(),
                sp.GetService<DeezSpoTag.Services.Download.Shared.PublicApiDefinitionCatalog>(),
                sessionEligibility: (slug, token) =>
                    sp.GetRequiredService<DeezSpoTag.Web.Services.PublicApiNotificationEligibility>()
                        .IsEligibleAsync(slug, token),
                alertTiming: async token =>
                {
                    var prefs = await sp.GetRequiredService<DeezSpoTag.Web.Services.Notifications.NotificationStore>()
                        .LoadPreferencesAsync();
                    return new DeezSpoTag.Web.Services.ProviderOutageTiming(
                        TimeSpan.FromMinutes(prefs.OutageGraceMinutes),
                        TimeSpan.FromMinutes(prefs.RecoveryStabilityMinutes));
                }));
        services.AddSingleton<DeezSpoTag.Integrations.Qobuz.IQobuzCredentialProvider, DeezSpoTag.Web.Services.PlatformAuthQobuzCredentialProvider>();
        services.AddSingleton<DeezSpoTag.Integrations.Qobuz.IQobuzPublicProviderRegistry>(sp =>
            new DeezSpoTag.Web.Services.QobuzPublicProviderRegistry(
                sp.GetRequiredService<IWebHostEnvironment>(),
                sp.GetRequiredService<IDataProtectionProvider>(),
                sp.GetRequiredService<ILogger<DeezSpoTag.Web.Services.QobuzPublicProviderRegistry>>(),
                sp.GetRequiredService<IHttpClientFactory>(),
                sp.GetRequiredService<DeezSpoTag.Services.Download.Shared.Models.INotificationSink>(),
                sp.GetService<DeezSpoTag.Services.Download.Shared.PublicApiDefinitionCatalog>(),
                sessionEligibility: (slug, token) =>
                    sp.GetRequiredService<DeezSpoTag.Web.Services.PublicApiNotificationEligibility>()
                        .IsEligibleAsync(slug, token),
                alertTiming: async token =>
                {
                    var prefs = await sp.GetRequiredService<DeezSpoTag.Web.Services.Notifications.NotificationStore>()
                        .LoadPreferencesAsync();
                    return new DeezSpoTag.Web.Services.ProviderOutageTiming(
                        TimeSpan.FromMinutes(prefs.OutageGraceMinutes),
                        TimeSpan.FromMinutes(prefs.RecoveryStabilityMinutes));
                }));
        services.AddSingleton<DeezSpoTag.Integrations.Tidal.ITidalCredentialProvider, DeezSpoTag.Web.Services.PlatformAuthTidalCredentialProvider>();
        services.AddSingleton<DeezSpoTag.Integrations.Tidal.ITidalPublicProviderRegistry>(sp =>
            new DeezSpoTag.Web.Services.TidalPublicProviderRegistry(
                sp.GetRequiredService<IWebHostEnvironment>(),
                sp.GetRequiredService<IDataProtectionProvider>(),
                sp.GetRequiredService<ILogger<DeezSpoTag.Web.Services.TidalPublicProviderRegistry>>(),
                sp.GetRequiredService<IHttpClientFactory>(),
                sp.GetRequiredService<DeezSpoTag.Services.Download.Shared.Models.INotificationSink>(),
                sp.GetService<DeezSpoTag.Services.Download.Shared.PublicApiDefinitionCatalog>(),
                sessionEligibility: (slug, token) =>
                    sp.GetRequiredService<DeezSpoTag.Web.Services.PublicApiNotificationEligibility>()
                        .IsEligibleAsync(slug, token),
                alertTiming: async token =>
                {
                    var prefs = await sp.GetRequiredService<DeezSpoTag.Web.Services.Notifications.NotificationStore>()
                        .LoadPreferencesAsync();
                    return new DeezSpoTag.Web.Services.ProviderOutageTiming(
                        TimeSpan.FromMinutes(prefs.OutageGraceMinutes),
                        TimeSpan.FromMinutes(prefs.RecoveryStabilityMinutes));
                }));
        services.AddSingleton<DeezSpoTag.Integrations.Deezer.IDeezerPublicProviderRegistry>(sp =>
            new DeezSpoTag.Web.Services.DeezerPublicProviderRegistry(
                sp.GetRequiredService<IWebHostEnvironment>(),
                sp.GetRequiredService<IDataProtectionProvider>(),
                sp.GetRequiredService<ILogger<DeezSpoTag.Web.Services.DeezerPublicProviderRegistry>>(),
                sp.GetRequiredService<IHttpClientFactory>(),
                sp.GetRequiredService<DeezSpoTag.Services.Download.Shared.Models.INotificationSink>(),
                sp.GetService<DeezSpoTag.Services.Download.Shared.PublicApiDefinitionCatalog>(),
                sessionEligibility: (slug, token) =>
                    sp.GetRequiredService<DeezSpoTag.Web.Services.PublicApiNotificationEligibility>()
                        .IsEligibleAsync(slug, token),
                alertTiming: async token =>
                {
                    var prefs = await sp.GetRequiredService<DeezSpoTag.Web.Services.Notifications.NotificationStore>()
                        .LoadPreferencesAsync();
                    return new DeezSpoTag.Web.Services.ProviderOutageTiming(
                        TimeSpan.FromMinutes(prefs.OutageGraceMinutes),
                        TimeSpan.FromMinutes(prefs.RecoveryStabilityMinutes));
                }));

        services.AddSingleton<DeezSpoTag.Integrations.Tidal.ITidalAccessTokenProvider, DeezSpoTag.Web.Services.TidalAccessTokenProvider>();
        services.AddSingleton<DeezSpoTag.Web.Services.CrossDeviceSyncService>();
        services.AddSingleton<DeezSpoTag.Web.Services.TracklistSongCacheStore>();
        services.AddSingleton<DeezSpoTag.Web.Services.SpotifyUserAuthStore>();
        services.AddSingleton<DeezSpoTag.Web.Services.ISpotifyUserContextAccessor, DeezSpoTag.Web.Services.SpotifyUserContextAccessor>();
        services.AddSingleton<DeezSpoTag.Web.Services.SpotifyUserStateProvider>();
        services.AddSingleton<DeezSpoTag.Services.Apple.AppleMusicCatalogService>();
        services.AddHostedService<DeezSpoTag.Web.Services.AppleBrowseRefreshHostedService>();
        services.AddHostedService<DeezSpoTag.Web.Services.YouTubeBrowseRefreshHostedService>();
        services.AddHostedService<DeezSpoTag.Web.Services.Audiomack.AudiomackBrowseRefreshHostedService>();
        services.AddHostedService<DeezSpoTag.Web.Services.HomeCacheRefreshHostedService>();
        services.AddHostedService<DeezSpoTag.Web.Services.DiscoverySpotlight.DiscoverySpotlightRefreshHostedService>();
        // PublicSessionRefreshHostedService (background public-API session keep-alive) is
        // deliberately not registered: silent renewal kept the local session file alive
        // without proving gateway download entitlement, so the status surfaces claimed
        // "verified" while the gateway still demanded manual verification at download
        // time. The service class is retained for the renewal/representation redesign.
        services.AddSingleton<DeezSpoTag.Web.Services.SpotifyBlobService>();
        services.AddSingleton<
            DeezSpoTag.Services.Download.Utils.ISpotifyLyricsAuthProvider,
            DeezSpoTag.Web.Services.SpotifyLyricsAuthProvider>();
        services.AddSingleton<DeezSpoTag.Web.Services.SpotifyAppTokenService>();
        services.AddSingleton<DeezSpoTag.Web.Services.AmazonMusicMetadataService>();
        services.AddSingleton<DeezSpoTag.Services.Download.Fallback.IAmazonFallbackTrackResolver>(sp =>
            sp.GetRequiredService<DeezSpoTag.Web.Services.AmazonMusicMetadataService>());
        services.AddSingleton<DeezSpoTag.Web.Services.SpotifyPathfinderMetadataClient>();
        services.AddSingleton<DeezSpoTag.Services.Download.Fallback.IFallbackSpotifySeedResolver>(sp =>
            new DeezSpoTag.Web.Services.FallbackSpotifySeedResolver(
                sp.GetRequiredService<DeezSpoTag.Web.Services.SpotifyPathfinderMetadataClient>()));
        services.AddSingleton<DeezSpoTag.Web.Services.SpotifyArtistServiceDependencies>(sp =>
            new DeezSpoTag.Web.Services.SpotifyArtistServiceDependencies(
                sp.GetRequiredService<DeezSpoTag.Web.Services.SpotifyPathfinderMetadataClient>(),
                sp.GetRequiredService<DeezSpoTag.Web.Services.SpotifyMetadataService>(),
                sp.GetRequiredService<DeezSpoTag.Web.Services.SpotifyDeezerLinkService>(),
                sp.GetRequiredService<DeezSpoTag.Web.Services.ShazamRecognitionService>(),
                sp.GetRequiredService<BackgroundWorkCoordinator>()));
        services.AddSingleton<DeezSpoTag.Web.Services.SpotifyDeezerAlbumResolver>();
        services.AddSingleton<DeezSpoTag.Web.Services.SpotifyCentralMetadataService>();
        services.AddSingleton<DeezSpoTag.Web.Services.SpotifyArtistService>();
        services.AddSingleton<DeezSpoTag.Web.Services.SpotifySearchService>();
        services.AddSingleton<DeezSpoTag.Web.Services.AppleVideoAtmosCapabilityService>();
        services.AddSingleton<DeezSpoTag.Services.Download.Fallback.IAppleAtmosCapabilityResolver>(sp =>
            sp.GetRequiredService<DeezSpoTag.Web.Services.AppleVideoAtmosCapabilityService>());
        services.AddSingleton<DeezSpoTag.Web.Services.AppleCatalogVideoAtmosEnricher>();
        services.AddSingleton<DeezSpoTag.Web.Services.DeezSpoTagSearchService>();
        services.AddSingleton<DeezSpoTag.Web.Services.SpotifyDesktopSearchService>();
        services.AddSingleton<DeezSpoTag.Web.Services.SpotifyMetadataService>();
        services.AddSingleton<DeezSpoTag.Web.Services.BoomplayMetadataService>();
        services.AddSingleton<DeezSpoTag.Web.Services.BoomplayDeezerMatchService>();
        services.AddSingleton<DeezSpoTag.Web.Services.BoomplayWatchlistMappingService>();
        services.AddSingleton<DeezSpoTag.Web.Services.DownloadControllerServices>();
        services.AddScoped<DeezSpoTag.Web.Services.LinkMapping.DeezerLinkMappingService>();
        services.AddScoped<DeezSpoTag.Services.Metadata.IMetadataResolver, DeezSpoTag.Web.Services.QobuzMetadataResolver>();
        services.AddScoped<DeezSpoTag.Services.Metadata.IMetadataResolver, DeezSpoTag.Web.Services.DeezerMetadataResolver>();
        foreach (var source in new[] { "tidal", "apple", "amazon" })
        {
            services.AddScoped<DeezSpoTag.Services.Metadata.IMetadataResolver>(sp =>
                new DeezSpoTag.Web.Services.CatalogDownloadMetadataResolver(source, sp));
        }
        services.AddSingleton<DeezSpoTag.Services.Download.ISpotifyArtworkResolver, DeezSpoTag.Web.Services.SpotifyArtworkResolver>();
        services.AddSingleton<DeezSpoTag.Web.Services.LastFmArtistImageService>();
        services.AddSingleton<DeezSpoTag.Services.Download.ILastFmArtistImageResolver>(sp =>
            sp.GetRequiredService<DeezSpoTag.Web.Services.LastFmArtistImageService>());
        services.AddSingleton<DeezSpoTag.Web.Services.AppleArtistBiographyService>();
        services.AddSingleton<DeezSpoTag.Web.Services.ArtistVisualSelectionService>();
        services.AddSingleton<DeezSpoTag.Services.Library.ArtistLocationOverrideStore>();
        // Artist location precedence: Apple Music, MusicBrainz, then Audiomack.
        // A manual override beats every online source. Registered here,
        // before the metadata holder that consumes it.
        services.AddSingleton<DeezSpoTag.Web.Services.ArtistLocation.MusicBrainzArtistLocationService>();
        services.AddSingleton<DeezSpoTag.Web.Services.ArtistLocation.ArtistLocationResolver>(sp =>
            new DeezSpoTag.Web.Services.ArtistLocation.ArtistLocationResolver(
                sp.GetRequiredService<ILogger<DeezSpoTag.Web.Services.ArtistLocation.ArtistLocationResolver>>(),
                new DeezSpoTag.Web.Services.ArtistLocation.IArtistLocationSource[] {
                DeezSpoTag.Web.Services.ArtistLocation.ArtistLocationResolver.CreateAppleSource(
                    sp.GetRequiredService<AppleArtistBiographyService>(),
                    sp.GetRequiredService<LibraryRepository>(),
                    sp.GetRequiredService<ArtistPageCacheRepository>(),
                    sp.GetRequiredService<ArtistArtworkCatalogService>(),
                    sp.GetRequiredService<ArtistAliasService>(),
                    sp.GetRequiredService<ArtistMetadataProviderGate>()),
                sp.GetRequiredService<DeezSpoTag.Web.Services.ArtistLocation.MusicBrainzArtistLocationService>(),
                // Audiomack stays as the fallback for the many artists MusicBrainz
                // has no geography for.
                DeezSpoTag.Web.Services.ArtistLocation.ArtistLocationResolver.CreateAudiomackSource(
                    sp.GetRequiredService<DeezSpoTag.Web.Services.Audiomack.AudiomackArtistLocationService>()) },
                sp.GetRequiredService<DeezSpoTag.Services.Library.ArtistLocationOverrideStore>()));
        services.AddSingleton<DeezSpoTag.Services.Library.ArtistAliasService>();
        services.AddSingleton<DeezSpoTag.Services.Library.ArtistAliasMergeService>();
        services.AddSingleton<DeezSpoTag.Web.Services.LibraryArtistMetadataServices>();
        services.AddSingleton<DeezSpoTag.Web.Services.LibraryArtistImageQueueDependencies>();
        services.AddSingleton<DeezSpoTag.Web.Services.SpotifyTracklistService>();
        services.AddSingleton<DeezSpoTag.Web.Services.SpotifyRecommendationService>();
        services.AddSingleton<DeezSpoTag.Web.Services.ISpotifyTracklistMatchQueue, DeezSpoTag.Web.Services.SpotifyTracklistMatchQueue>();
        services.AddSingleton<DeezSpoTag.Web.Services.ISpotifyTracklistMatchStore, DeezSpoTag.Web.Services.SpotifyTracklistMatchStore>();
        services.AddSingleton<DeezSpoTag.Web.Services.SpotifyTracklistMatchBackgroundService>();
        AddDeferredHostedService<DeezSpoTag.Web.Services.SpotifyTracklistMatchBackgroundService>(
            services,
            StartupWorkerCategory.Deferred,
            "Spotify tracklist matching queue after HTTP readiness.");
        services.AddSingleton<DeezSpoTag.Web.Services.SpotifyDeezerLinkService>();
        services.AddSingleton<DeezSpoTag.Web.Services.SpotifyFavoritesService>();
        services.AddSingleton<DeezSpoTag.Web.Services.DeezerFavoritesService>();
        // Typed clients: AddHttpClient registers the provider itself, so these must not also be
        // registered as singletons or the last registration silently wins.
        services.AddHttpClient<DeezSpoTag.Web.Services.Favorites.QobuzFavoritesService>();
        services.AddHttpClient<DeezSpoTag.Web.Services.Favorites.AppleMusicFavoritesService>();
        services.AddHttpClient<DeezSpoTag.Web.Services.Favorites.TidalFavoritesService>();
        services.AddHttpClient<DeezSpoTag.Web.Services.Favorites.DiscogsFavoritesService>();
        services.AddSingleton<DeezSpoTag.Web.Services.Favorites.YouTubeMusicFavoritesService>();
        // The Favorites tab renders whatever is registered, so each provider is registered through
        // the interface rather than by concrete type.
        services.AddSingleton<DeezSpoTag.Web.Services.Favorites.IFavoritesProvider>(
            sp => sp.GetRequiredService<DeezSpoTag.Web.Services.SpotifyFavoritesService>());
        services.AddSingleton<DeezSpoTag.Web.Services.Favorites.IFavoritesProvider>(
            sp => sp.GetRequiredService<DeezSpoTag.Web.Services.DeezerFavoritesService>());
        services.AddSingleton<DeezSpoTag.Web.Services.Favorites.IFavoritesProvider>(
            sp => sp.GetRequiredService<DeezSpoTag.Web.Services.Favorites.QobuzFavoritesService>());
        services.AddSingleton<DeezSpoTag.Web.Services.Favorites.IFavoritesProvider>(
            sp => sp.GetRequiredService<DeezSpoTag.Web.Services.Favorites.AppleMusicFavoritesService>());
        services.AddSingleton<DeezSpoTag.Web.Services.Favorites.IFavoritesProvider>(
            sp => sp.GetRequiredService<DeezSpoTag.Web.Services.Favorites.TidalFavoritesService>());
        services.AddSingleton<DeezSpoTag.Web.Services.Favorites.IFavoritesProvider>(
            sp => sp.GetRequiredService<DeezSpoTag.Web.Services.Favorites.YouTubeMusicFavoritesService>());
        services.AddSingleton<DeezSpoTag.Web.Services.Favorites.IFavoritesProvider>(
            sp => sp.GetRequiredService<DeezSpoTag.Web.Services.Favorites.DiscogsFavoritesService>());
        services.AddSingleton<DeezSpoTag.Web.Services.Favorites.FavoritesProviderRegistry>();
        services.AddSingleton<DeezSpoTag.Web.Services.ArtistWatchPlatformDependencies>(sp =>
            new DeezSpoTag.Web.Services.ArtistWatchPlatformDependencies(
                sp.GetRequiredService<DeezSpoTag.Web.Services.SpotifyArtistService>(),
                sp.GetRequiredService<DeezSpoTag.Web.Services.SpotifyMetadataService>(),
                sp.GetRequiredService<DeezSpoTag.Services.Apple.AppleMusicCatalogService>(),
                sp.GetRequiredService<DeezSpoTag.Integrations.Deezer.DeezerClient>(),
                sp.GetRequiredService<DeezSpoTag.Services.Metadata.Qobuz.QobuzArtistService>(),
                sp.GetRequiredService<DeezSpoTag.Integrations.Qobuz.IQobuzApiClient>(),
                sp.GetRequiredService<DeezSpoTag.Integrations.Tidal.ITidalAccessTokenProvider>(),
                sp.GetRequiredService<IHttpClientFactory>()));
        services.AddSingleton<DeezSpoTag.Web.Services.ArtistWatchService>();
        services.AddSingleton<DeezSpoTag.Web.Services.MediaServerLibraryRefreshService>();
        services.AddSingleton<DeezSpoTag.Web.Services.MediaServerRefreshOutboxService>();
        AddDeferredHostedService<DeezSpoTag.Web.Services.MediaServerRefreshOutboxService>(
            services,
            StartupWorkerCategory.Deferred,
            "Durable media-server library refresh processing after HTTP readiness.");
        // Explicit construction: PlaylistVisualService has several public constructors
        // (the shorter ones are for tests), so resolve collaborators here. The settings
        // service is optional so playlist visuals still work in hosts without one.
        services.AddSingleton<DeezSpoTag.Web.Services.PlaylistVisualService>(sp =>
            new DeezSpoTag.Web.Services.PlaylistVisualService(
                sp.GetRequiredService<IHttpClientFactory>(),
                sp.GetRequiredService<IWebHostEnvironment>(),
                sp.GetService<DeezSpoTag.Services.Apple.AppleMusicCatalogService>(),
                sp.GetRequiredService<ILogger<DeezSpoTag.Web.Services.PlaylistVisualService>>(),
                sp.GetService<DeezSpoTag.Services.Settings.DeezSpoTagSettingsService>()));
        services.AddSingleton<DeezSpoTag.Web.Services.SharedIdentityResolver>();
        // Resolving a local track to a streaming platform's catalog id. Every collaborator is
        // resolved optionally because each one gates one platform: a deployment with no Apple
        // subscription must still start and still sync the platforms it does have.
        services.AddSingleton<DeezSpoTag.Web.Services.PlatformTrackIdentityResolver>(sp =>
            new DeezSpoTag.Web.Services.PlatformTrackIdentityResolver(
                sp.GetRequiredService<DeezSpoTag.Services.Library.LibraryRepository>(),
                sp.GetService<DeezSpoTag.Web.Services.SpotifyPathfinderMetadataClient>(),
                sp.GetService<DeezSpoTag.Integrations.Deezer.DeezerClient>(),
                sp.GetService<DeezSpoTag.Services.Metadata.Qobuz.QobuzTrackResolver>(),
                sp.GetService<DeezSpoTag.Services.Apple.AppleMusicCatalogService>(),
                sp.GetService<DeezSpoTag.Integrations.Tidal.TidalCatalogClient>(),
                sp.GetService<DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient>(),
                sp.GetService<ILogger<DeezSpoTag.Web.Services.PlatformTrackIdentityResolver>>(),
                // The Apple storefront comes from the destination's own credential rather than a
                // second store, so an Apple search can never scope itself to a different catalog
                // from the one the playlist is written into.
                sp.GetRequiredService<DeezSpoTag.Web.Services.PlatformSyncConnectionProvider>().GetAppleAsync));
        services.AddSingleton<DeezSpoTag.Web.Services.PlaylistSyncService.PlaylistSyncDependencies>(sp =>
            new DeezSpoTag.Web.Services.PlaylistSyncService.PlaylistSyncDependencies
            {
                  PlaylistSyncEngine = sp.GetRequiredService<DeezSpoTag.Web.Services.PlaylistSyncEngine>(),
                LibraryRepository = sp.GetRequiredService<DeezSpoTag.Services.Library.LibraryRepository>(),
                LocalIdentityResolver = sp.GetRequiredService<DeezSpoTag.Services.Library.ILocalTrackAmbiguityResolver>(),
                SpotifyMetadataService = sp.GetRequiredService<DeezSpoTag.Web.Services.SpotifyMetadataService>(),
                PlexApiClient = sp.GetRequiredService<DeezSpoTag.Integrations.Plex.PlexApiClient>(),
                JellyfinApiClient = sp.GetRequiredService<DeezSpoTag.Integrations.Jellyfin.JellyfinApiClient>(),
                NavidromeApiClient = sp.GetRequiredService<DeezSpoTag.Integrations.Navidrome.NavidromeApiClient>(),
                AuthService = sp.GetRequiredService<DeezSpoTag.Web.Services.PlatformAuthService>(),
                PlaylistVisualService = sp.GetRequiredService<DeezSpoTag.Web.Services.PlaylistVisualService>(),
                MediaServerRefreshService = sp.GetRequiredService<DeezSpoTag.Web.Services.MediaServerLibraryRefreshService>(),
                SharedIdentityResolver = sp.GetRequiredService<DeezSpoTag.Web.Services.SharedIdentityResolver>(),
                CrossDeviceSyncService = sp.GetRequiredService<DeezSpoTag.Web.Services.CrossDeviceSyncService>(),
                PlaylistSyncTargetRegistry = sp.GetRequiredService<PlaylistSyncTargetRegistry>(),
                PlatformTrackIdentityResolver = sp.GetRequiredService<DeezSpoTag.Web.Services.PlatformTrackIdentityResolver>(),
                Logger = sp.GetRequiredService<ILogger<DeezSpoTag.Web.Services.PlaylistSyncService>>()
            });
        services.AddSingleton<DeezSpoTag.Web.Services.PlaylistSyncService>();
        services.AddSingleton<DeezSpoTag.Web.Services.ArtistPopularSongsSyncService>();
        services.AddScoped<DeezSpoTag.Web.Services.SpotifyHomeFeedCollaborators>(sp =>
            new DeezSpoTag.Web.Services.SpotifyHomeFeedCollaborators
            {
                PathfinderClient = sp.GetRequiredService<DeezSpoTag.Web.Services.SpotifyPathfinderMetadataClient>(),
                SettingsService = sp.GetRequiredService<DeezSpoTag.Services.Settings.ISettingsService>(),
                BlobService = sp.GetRequiredService<DeezSpoTag.Web.Services.SpotifyBlobService>(),
                PlatformAuthService = sp.GetRequiredService<DeezSpoTag.Web.Services.PlatformAuthService>(),
                UserAuthStore = sp.GetRequiredService<DeezSpoTag.Web.Services.SpotifyUserAuthStore>(),
                UserContextAccessor = sp.GetRequiredService<DeezSpoTag.Web.Services.ISpotifyUserContextAccessor>()
            });
        services.AddScoped<DeezSpoTag.Web.Services.SpotifyHomeFeedRuntimeService>();
        services.AddSingleton<DeezSpoTag.Web.Services.SpotifyHomeFeedRefreshHostedService>();
        AddDeferredHostedService<DeezSpoTag.Web.Services.SpotifyHomeFeedRefreshHostedService>(
            services,
            StartupWorkerCategory.Deferred,
            "Spotify home feed refresh after HTTP readiness.");
        services.AddScoped<DeezSpoTag.Web.Controllers.Api.SpotifyCredentialsApiControllerCore.SpotifyCredentialsCollaborators>(sp =>
            new DeezSpoTag.Web.Controllers.Api.SpotifyCredentialsApiControllerCore.SpotifyCredentialsCollaborators
            {
                PlatformAuthService = sp.GetRequiredService<DeezSpoTag.Web.Services.PlatformAuthService>(),
                UserAuthStore = sp.GetRequiredService<DeezSpoTag.Web.Services.SpotifyUserAuthStore>(),
                BlobService = sp.GetRequiredService<DeezSpoTag.Web.Services.SpotifyBlobService>(),
                PathfinderMetadataClient = sp.GetRequiredService<DeezSpoTag.Web.Services.SpotifyPathfinderMetadataClient>(),
                ConfigStore = sp.GetRequiredService<DeezSpoTag.Web.Services.LibraryConfigStore>(),
                Configuration = sp.GetRequiredService<IConfiguration>(),
                HttpClientFactory = sp.GetRequiredService<IHttpClientFactory>()
            });
        services.AddScoped<DeezSpoTag.Web.Controllers.Api.DeezerDownloadCollaborators>(sp =>
            new DeezSpoTag.Web.Controllers.Api.DeezerDownloadCollaborators(
                sp.GetRequiredService<DeezSpoTag.Web.Services.DownloadOrchestrationService>(),
                sp.GetRequiredService<DeezSpoTag.Services.Download.Queue.DownloadQueueRepository>(),
                sp.GetRequiredService<DeezSpoTag.Services.Download.Shared.DeezSpoTagApp>(),
                sp.GetRequiredService<DeezSpoTag.Services.Settings.DeezSpoTagSettingsService>(),
                sp.GetRequiredService<DeezSpoTag.Integrations.Deezer.DeezerGatewayService>(),
                sp.GetRequiredService<DeezSpoTag.Web.Services.BoomplayMetadataService>(),
                sp,
                sp.GetRequiredService<DeezSpoTag.Services.Download.Deezer.IDeezerPublicDownloadService>()));
        services.AddSingleton<DeezSpoTag.Web.Services.Audiomack.AudiomackWebCredentialsProvider>();
        services.AddSingleton<DeezSpoTag.Web.Services.Audiomack.AudiomackApiClient>();
        services.AddSingleton<DeezSpoTag.Web.Services.Audiomack.AudiomackArtistLocationService>();
        services.AddScoped<DeezSpoTag.Web.Controllers.ApiController.ApiControllerMusicServices>(sp =>
            new DeezSpoTag.Web.Controllers.ApiController.ApiControllerMusicServices(
                sp.GetRequiredService<DeezSpoTag.Services.Apple.AppleMusicCatalogService>(),
                sp.GetRequiredService<IHttpClientFactory>(),
                sp.GetRequiredService<DeezSpoTag.Services.Download.ISpotifyIdResolver>(),
                sp.GetRequiredService<DeezSpoTag.Services.Download.ISpotifyArtworkResolver>(),
                sp.GetRequiredService<DeezSpoTag.Services.Download.ILastFmArtistImageResolver>(),
                sp.GetRequiredService<DeezSpoTag.Web.Services.SpotifyArtistService>(),
                sp.GetRequiredService<DeezSpoTag.Web.Services.AmazonMusicMetadataService>()));
        services.AddScoped<DeezSpoTag.Web.Controllers.ApiController.ApiControllerDependencies>(sp =>
            new DeezSpoTag.Web.Controllers.ApiController.ApiControllerDependencies
            {
                Logger = sp.GetRequiredService<ILogger<DeezSpoTag.Web.Controllers.ApiController>>(),
                DeezerClient = sp.GetRequiredService<DeezSpoTag.Integrations.Deezer.DeezerClient>(),
                DeezerGatewayService = sp.GetRequiredService<DeezSpoTag.Integrations.Deezer.DeezerGatewayService>(),
                SettingsService = sp.GetRequiredService<DeezSpoTag.Services.Settings.DeezSpoTagSettingsService>(),
                LoginStorage = sp.GetRequiredService<DeezSpoTag.Services.Authentication.ILoginStorageService>(),
                LibraryConfigStore = sp.GetRequiredService<DeezSpoTag.Web.Services.LibraryConfigStore>(),
                ArtistPageCache = sp.GetRequiredService<DeezSpoTag.Services.Library.ArtistPageCacheRepository>(),
                MusicServices = sp.GetRequiredService<DeezSpoTag.Web.Controllers.ApiController.ApiControllerMusicServices>(),
                TracklistSongCacheStore = sp.GetRequiredService<DeezSpoTag.Web.Services.TracklistSongCacheStore>(),
                CrossDeviceSyncService = sp.GetRequiredService<DeezSpoTag.Web.Services.CrossDeviceSyncService>(),
                TidalAccessTokenProvider = sp.GetRequiredService<DeezSpoTag.Integrations.Tidal.ITidalAccessTokenProvider>(),
                AudiomackArtistLocation = sp.GetRequiredService<DeezSpoTag.Web.Services.Audiomack.AudiomackArtistLocationService>()
            });
        services.AddSingleton<DeezSpoTag.Web.Services.WatchlistEngine.PlaylistWatchPlatformServices>(sp =>
            new DeezSpoTag.Web.Services.WatchlistEngine.PlaylistWatchPlatformServices
            {
                YouTubeMusicClient = sp.GetRequiredService<DeezSpoTag.Integrations.YouTube.YouTubeMusicSearchClient>(),
                SpotifyMetadataService = sp.GetRequiredService<DeezSpoTag.Web.Services.SpotifyMetadataService>(),
                SpotifyPathfinderMetadataClient = sp.GetRequiredService<DeezSpoTag.Web.Services.SpotifyPathfinderMetadataClient>(),
                SpotifyArtistService = sp.GetRequiredService<DeezSpoTag.Web.Services.SpotifyArtistService>(),
                DeezerClient = sp.GetRequiredService<DeezSpoTag.Integrations.Deezer.DeezerClient>(),
                DeezerGatewayService = sp.GetRequiredService<DeezSpoTag.Integrations.Deezer.DeezerGatewayService>(),
                AppleCatalogService = sp.GetRequiredService<DeezSpoTag.Services.Apple.AppleMusicCatalogService>(),
                BoomplayMetadataService = sp.GetRequiredService<DeezSpoTag.Web.Services.BoomplayMetadataService>(),
                BoomplayWatchlistMappingService = sp.GetRequiredService<DeezSpoTag.Web.Services.BoomplayWatchlistMappingService>(),
                AudiomackClient = sp.GetRequiredService<DeezSpoTag.Web.Services.Audiomack.AudiomackApiClient>(),
                AudiomackIdentityResolver = sp.GetRequiredService<DeezSpoTag.Services.Download.Identity.ITrackIdentityResolver>(),
                PlatformAuthService = sp.GetRequiredService<DeezSpoTag.Web.Services.PlatformAuthService>(),
                LibraryRecommendationService = sp.GetRequiredService<DeezSpoTag.Web.Services.LibraryRecommendationService>(),
                HttpClientFactory = sp.GetRequiredService<IHttpClientFactory>(),
                TidalAccessTokenProvider = sp.GetRequiredService<DeezSpoTag.Integrations.Tidal.ITidalAccessTokenProvider>()
            });
        services.AddSingleton<DeezSpoTag.Web.Services.WatchlistEngine.PlaylistWatchRuntimeServices>(sp =>
            new DeezSpoTag.Web.Services.WatchlistEngine.PlaylistWatchRuntimeServices
            {
                PlaylistVisualService = sp.GetRequiredService<DeezSpoTag.Web.Services.PlaylistVisualService>(),
                WatchlistQueueAdmissionService = sp.GetService<DeezSpoTag.Web.Services.WatchlistQueueAdmissionService>(),
                ActivitiesRealtimeService = sp.GetRequiredService<DeezSpoTag.Web.Services.ActivitiesRealtimeService>(),
                WatchlistStateService = sp.GetRequiredService<DeezSpoTag.Web.Services.WatchlistStateService>(),
                WatchlistHistoryService = sp.GetRequiredService<DeezSpoTag.Web.Services.WatchlistHistoryService>()
            });
        services.AddSingleton<DeezSpoTag.Web.Services.WatchlistQueueAdmissionService>();
        services.AddSingleton<DeezSpoTag.Web.Services.WatchlistPublicApiReadinessService>();
        services.AddSingleton<DeezSpoTag.Web.Services.WatchlistStateService>();
        services.AddSingleton<DeezSpoTag.Web.Services.WatchlistHistoryService>();
        services.AddSingleton<DeezSpoTag.Web.Services.WatchlistLocalIdentityResolver>();
        services.AddSingleton<DeezSpoTag.Services.Library.ILocalTrackAmbiguityResolver>(
            sp => sp.GetRequiredService<DeezSpoTag.Web.Services.WatchlistLocalIdentityResolver>());
        services.AddSingleton<DeezSpoTag.Web.Services.WatchlistEngine>();
        // The engine is internal, so this interface is the only way a public controller can read
        // playlist candidates. Without this alias the consumer's optional parameter silently
        // resolved to null and its endpoint always reported "no tracks to sync".
        services.AddSingleton<DeezSpoTag.Web.Services.IWatchlistTrackCandidateSource>(
            sp => sp.GetRequiredService<DeezSpoTag.Web.Services.WatchlistEngine>());
        services.AddSingleton<DeezSpoTag.Web.Services.PlaylistWatchReconciler>(sp =>
            new DeezSpoTag.Web.Services.PlaylistWatchReconciler(
                sp.GetRequiredService<DeezSpoTag.Web.Services.WatchlistEngine>()));
        services.AddSingleton<DeezSpoTag.Web.Services.WatchlistPostDownloadSyncService>();
        services.AddSingleton<DeezSpoTag.Web.Services.WatchlistRunSignal>();
        // Target-sync execution runs in its own worker, woken only through this signal.
        // The Watchlist coordinator records requests; it never drains them inline.
        services.AddSingleton<DeezSpoTag.Web.Services.WatchlistTargetSyncSignal>();
        services.AddHostedService<DeezSpoTag.Web.Services.WatchlistTargetSyncWorker>();
        services.AddSingleton<DeezSpoTag.Web.Services.PlaylistPlatformSnapshotCoordinator>();
        services.AddSingleton<DeezSpoTag.Web.Services.WatchlistRunCoordinator>();
        services.AddScoped<DeezSpoTag.Web.Controllers.Api.LibraryPlaylistWatchlistDependencies>(sp =>
            new DeezSpoTag.Web.Controllers.Api.LibraryPlaylistWatchlistDependencies
            {
                PlaylistSyncTargetRegistry = sp.GetRequiredService<PlaylistSyncTargetRegistry>(),
                PlaylistSyncScheduleStore = sp.GetRequiredService<DeezSpoTag.Web.Services.PlaylistSyncScheduleStore>(),
                Repository = sp.GetRequiredService<DeezSpoTag.Services.Library.LibraryRepository>(),
                ConfigStore = sp.GetRequiredService<DeezSpoTag.Web.Services.LibraryConfigStore>(),
                PlaylistWatchReconciler = sp.GetRequiredService<DeezSpoTag.Web.Services.PlaylistWatchReconciler>(),
                PlaylistSyncService = sp.GetRequiredService<DeezSpoTag.Web.Services.PlaylistSyncService>(),
                PlaylistVisualService = sp.GetRequiredService<DeezSpoTag.Web.Services.PlaylistVisualService>(),
                QueueRepository = sp.GetRequiredService<DeezSpoTag.Services.Download.Queue.DownloadQueueRepository>(),
                ProfileResolutionService = sp.GetRequiredService<DeezSpoTag.Web.Services.AutoTagProfileResolutionService>(),
                BoomplayMetadataService = sp.GetRequiredService<DeezSpoTag.Web.Services.BoomplayMetadataService>(),
                AudiomackClient = sp.GetRequiredService<DeezSpoTag.Web.Services.Audiomack.AudiomackApiClient>(),
                WatchlistFinalizationService = sp.GetService<DeezSpoTag.Web.Services.WatchlistFinalizationService>(),
                WatchlistRunCoordinator = sp.GetService<DeezSpoTag.Web.Services.WatchlistRunCoordinator>(),
                SettingsService = sp.GetService<DeezSpoTag.Services.Settings.DeezSpoTagSettingsService>(),
                QueueApp = sp.GetService<DeezSpoTag.Services.Download.Shared.DeezSpoTagApp>()
            });
        AddDeferredHostedService<DeezSpoTag.Web.Services.WatchlistRunCoordinator>(
            services,
            StartupWorkerCategory.Deferred,
            "Playlist and artist watch polling after HTTP readiness.");
        services.AddSingleton<DeezSpoTag.Web.Services.MediaServerSoundtrackStore>();
        services.AddSingleton<DeezSpoTag.Web.Services.MediaServerSoundtrackCacheRepository>();
        services.AddSingleton<DeezSpoTag.Web.Services.MediaServerImageCacheService>();
        services.AddSingleton<DeezSpoTag.Web.Services.MediaServerSoundtrackService.Dependencies>(sp =>
            new DeezSpoTag.Web.Services.MediaServerSoundtrackService.Dependencies
            {
                PlatformAuthService = sp.GetRequiredService<DeezSpoTag.Web.Services.PlatformAuthService>(),
                PlexApiClient = sp.GetRequiredService<DeezSpoTag.Integrations.Plex.PlexApiClient>(),
                JellyfinApiClient = sp.GetRequiredService<DeezSpoTag.Integrations.Jellyfin.JellyfinApiClient>(),
                SpotifySearchService = sp.GetRequiredService<DeezSpoTag.Web.Services.SpotifySearchService>(),
                DeezerClient = sp.GetRequiredService<DeezSpoTag.Integrations.Deezer.DeezerClient>(),
                MusicBrainzClient = sp.GetRequiredService<DeezSpoTag.Web.Services.AutoTag.MusicBrainzClient>(),
                Store = sp.GetRequiredService<DeezSpoTag.Web.Services.MediaServerSoundtrackStore>(),
                CacheRepository = sp.GetRequiredService<DeezSpoTag.Web.Services.MediaServerSoundtrackCacheRepository>(),
                HttpClientFactory = sp.GetRequiredService<IHttpClientFactory>(),
                HostLifetime = sp.GetService<IHostApplicationLifetime>()
            });
        services.AddSingleton<DeezSpoTag.Web.Services.MediaServerSoundtrackService>();
        services.AddScoped<DeezSpoTag.Web.Services.DiscoverySpotlight.DiscoverySpotlightService>();
        services.AddSingleton<DeezSpoTag.Web.Services.MediaServerSoundtrackMonitorService>();
        AddDeferredHostedService<DeezSpoTag.Web.Services.MediaServerSoundtrackMonitorService>(
            services,
            StartupWorkerCategory.Deferred,
            "Media server soundtrack monitor after HTTP readiness.");
        services.AddSingleton<DeezSpoTag.Services.Matching.TrackMatchService>();
        services.AddSingleton<DeezSpoTag.Services.Download.Queue.DownloadCancellationRegistry>();
        services.AddSingleton<DeezSpoTag.Services.Download.Queue.DownloadRetryScheduler>(sp =>
            new DeezSpoTag.Services.Download.Queue.DownloadRetryScheduler(
                sp.GetRequiredService<DeezSpoTag.Services.Download.Queue.DownloadQueueRepository>(),
                sp.GetRequiredService<DeezSpoTag.Services.Settings.DeezSpoTagSettingsService>(),
                sp.GetRequiredService<DeezSpoTag.Services.Download.IActivityLogWriter>(),
                sp.GetRequiredService<DeezSpoTag.Services.Download.Shared.Models.IDeezSpoTagListener>(),
                sp.GetRequiredService<ILogger<DeezSpoTag.Services.Download.Queue.DownloadRetryScheduler>>(),
                sp.GetRequiredService<DeezSpoTag.Services.Download.Queue.DownloadCancellationRegistry>(),
                () => sp.GetRequiredService<DeezSpoTag.Web.Services.DownloadOrchestrationService>().MarkRetryQueued()));
        services.AddSingleton<DeezSpoTag.Services.Download.PublicApiSessionVerificationStore>();
        services.AddSingleton<DeezSpoTag.Services.Download.Queue.VerificationRetryService>();
        services.AddSingleton<DeezSpoTag.Web.Services.SystemStatsService>();
        services.AddSingleton<DeezSpoTag.Services.Download.Shared.SignedSessionCoordinator>();
        services.AddSingleton<DeezSpoTag.Services.Download.Shared.PublicApiDefinitionCatalog>(sp =>
            new DeezSpoTag.Services.Download.Shared.PublicApiDefinitionCatalog(
                new DeezSpoTag.Services.Security.ProtectedCredentialFileStore(
                    sp.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(),
                    "DeezSpoTag.PublicApi.Definitions"),
                Path.Join(AppDataPaths.GetDataRoot(sp.GetRequiredService<IWebHostEnvironment>()), "autotag", "public-api-definition-overrides.json")));
        services.AddSingleton<DeezSpoTag.Services.Download.Qobuz.IQobuzDownloadService>(sp =>
            new DeezSpoTag.Services.Download.Qobuz.QobuzDownloadService(
                sp.GetRequiredService<ILogger<DeezSpoTag.Services.Download.Qobuz.QobuzDownloadService>>(),
                sp.GetRequiredService<IOptions<DeezSpoTag.Integrations.Qobuz.QobuzApiConfig>>(),
                sp.GetRequiredService<DeezSpoTag.Integrations.Qobuz.IQobuzCredentialProvider>(),
                sp.GetRequiredService<DeezSpoTag.Services.Download.Shared.SignedSessionCoordinator>(),
                sp.GetRequiredService<DeezSpoTag.Integrations.Qobuz.IQobuzPublicProviderRegistry>(),
                sp.GetRequiredService<DeezSpoTag.Services.Download.Shared.PublicApiDefinitionCatalog>().BuildOptionsResolver("qobuz")));
        services.AddSingleton<DeezSpoTag.Services.Download.Qobuz.QobuzEngineProcessor>();
        services.AddSingleton<DeezSpoTag.Services.Download.Amazon.IAmazonDownloadService>(sp =>
            new DeezSpoTag.Services.Download.Amazon.AmazonDownloadService(
                sp.GetRequiredService<ILogger<DeezSpoTag.Services.Download.Amazon.AmazonDownloadService>>(),
                sp.GetRequiredService<DeezSpoTag.Integrations.Amazon.IAmazonPublicProviderRegistry>(),
                sp.GetRequiredService<DeezSpoTag.Services.Download.Shared.SignedSessionCoordinator>(),
                sp.GetService<DeezSpoTag.Services.Download.Fallback.IAmazonFallbackTrackResolver>(),
                sp.GetRequiredService<DeezSpoTag.Services.Download.Shared.PublicApiDefinitionCatalog>().BuildOptionsResolver("amazon")));
        services.AddSingleton<DeezSpoTag.Services.Download.Amazon.AmazonEngineProcessor>();
        services.AddSingleton<DeezSpoTag.Services.Download.Deezer.IDeezerPublicDownloadService>(sp =>
            new DeezSpoTag.Services.Download.Deezer.DeezerPublicDownloadService(
                sp.GetRequiredService<ILogger<DeezSpoTag.Services.Download.Deezer.DeezerPublicDownloadService>>(),
                sp.GetRequiredService<DeezSpoTag.Integrations.Deezer.IDeezerPublicProviderRegistry>(),
                sp.GetRequiredService<DeezSpoTag.Services.Download.Shared.SignedSessionCoordinator>(),
                sp,
                sp.GetRequiredService<DeezSpoTag.Services.Download.Shared.PublicApiDefinitionCatalog>().BuildOptionsResolver("deezer")));
        services.AddSingleton<DeezSpoTag.Services.Download.Tidal.TidalDownloadService>(sp =>
            new DeezSpoTag.Services.Download.Tidal.TidalDownloadService(
                sp.GetRequiredService<ILogger<DeezSpoTag.Services.Download.Tidal.TidalDownloadService>>(),
                sp.GetRequiredService<DeezSpoTag.Services.Download.Tidal.TidalApiProviderSource>(),
                sp.GetRequiredService<DeezSpoTag.Integrations.Tidal.ITidalAccessTokenProvider>(),
                sp.GetRequiredService<DeezSpoTag.Services.Download.Shared.SignedSessionCoordinator>(),
                sp.GetService<DeezSpoTag.Integrations.Tidal.TidalCatalogClient>(),
                sp.GetRequiredService<DeezSpoTag.Services.Download.Shared.PublicApiDefinitionCatalog>().BuildOptionsResolver("tidal")));
        services.AddSingleton<DeezSpoTag.Services.Download.Tidal.TidalEngineProcessor>();
        services.AddSingleton<DeezSpoTag.Services.Download.Apple.IAppleDownloadService, DeezSpoTag.Services.Download.Apple.AppleDownloadService>();
        services.AddSingleton<DeezSpoTag.Services.Download.Apple.AppleWebPlaybackClient>();
        services.AddSingleton<DeezSpoTag.Services.Download.Apple.AppleHlsDownloader>();
        services.AddSingleton<DeezSpoTag.Services.Download.Apple.AppleExternalToolRunner>();
        services.AddSingleton<DeezSpoTag.Services.Download.Apple.AppleWidevineLicenseClient>();
        services.AddSingleton<DeezSpoTag.Services.Download.Apple.AppleEngineProcessor>();
        services.AddScoped<DeezSpoTag.Services.Download.Queue.IQueuedDownloadPayloadResolver, DeezSpoTag.Web.Services.DownloadIntentQueuedPayloadResolver>();
        services.AddSingleton<DeezSpoTag.Web.Services.ManualUnavailableRetryService>();
        AddDeferredHostedService<DeezSpoTag.Web.Services.ManualUnavailableRetryService>(
            services,
            StartupWorkerCategory.Deferred,
            "Manual unavailable track retry sweep after HTTP readiness.");
        services.AddScoped<DeezSpoTag.Web.Services.DownloadIntentService>();
        services.AddScoped<DeezSpoTag.Web.Services.TrackAvailabilityService>();
        services.AddSingleton<DeezSpoTag.Services.Download.ISpotifyIdResolver, DeezSpoTag.Web.Services.SpotifyIdResolver>();
        services.AddSingleton<DeezSpoTag.Services.Download.Identity.ITrackIdentityResolver, DeezSpoTag.Web.Services.TrackIdentityResolver>();
        services.AddSingleton<DeezSpoTag.Web.Services.SpotifyAuthWarmupService>();
        AddDeferredHostedService<DeezSpoTag.Web.Services.SpotifyAuthWarmupService>(
            services,
            StartupWorkerCategory.Deferred,
            "Spotify auth environment warmup after HTTP readiness with a hard timeout.");
        services.AddSingleton<LibraryDbService>();
        services.AddSingleton<DeezSpoTag.Services.Genre.PersonalGenreStore>();
        // Owns the genre-normalization preferences and serves them to the
        // tag-writing paths, so those no longer read the general settings.
        services.AddSingleton<DeezSpoTag.Services.Genre.GenreNormalizationProvider>();
        services.AddHostedService(sp => sp.GetRequiredService<DeezSpoTag.Services.Genre.GenreNormalizationProvider>());
        services.AddSingleton<DeezSpoTag.Web.Services.PersonalGenreService>();
        services.AddSingleton<DeezSpoTag.Services.Library.LibraryRepository>();
        services.AddSingleton<DeezSpoTag.Services.Library.AudioQualitySignalAnalyzer>();
        services.AddSingleton<DeezSpoTag.Web.Services.SpectrogramService>();
        services.AddSingleton<DeezSpoTag.Web.Services.LibraryConfigStore>();
        services.AddSingleton<DeezSpoTag.Web.Services.LibraryStatsSnapshotService>();
        services.AddSingleton<DeezSpoTag.Web.Services.LibraryRuntimeSnapshotService>();
        services.AddSingleton<DeezSpoTag.Web.Services.ILibraryRuntimeSnapshotProvider>(
            sp => sp.GetRequiredService<DeezSpoTag.Web.Services.LibraryRuntimeSnapshotService>());
        services.AddSingleton<DeezSpoTag.Web.Services.AutoTagFolderScopeDependencies>(sp =>
            new DeezSpoTag.Web.Services.AutoTagFolderScopeDependencies(
                sp.GetRequiredService<DeezSpoTag.Services.Library.LibraryRepository>(),
                sp.GetRequiredService<DeezSpoTag.Web.Services.LibraryConfigStore>()));
        services.AddSingleton<DeezSpoTag.Web.Services.LocalLibraryScanner>();
        services.AddSingleton<DeezSpoTag.Web.Services.KnownLibraryFileIngestionService>();
        services.AddSingleton<DeezSpoTag.Web.Services.LibraryScanRunner>();
        RegisterStartupWorker<DeezSpoTag.Web.Services.LibraryScanRunner>(
            services,
            StartupWorkerCategory.Manual,
            "Explicit library scans only when requested by the user or API.");
        services.AddSingleton<DeezSpoTag.Web.Services.LibraryArtistImageQueueService>();
        AddDeferredHostedService<DeezSpoTag.Web.Services.LibraryArtistImageQueueService>(
            services,
            StartupWorkerCategory.Deferred,
            "Library artist image queue after HTTP readiness.");
        services.AddSingleton<DeezSpoTag.Web.Services.LibraryArtistMetadataQueueService>();
        AddDeferredHostedService<DeezSpoTag.Web.Services.LibraryArtistMetadataQueueService>(
            services,
            StartupWorkerCategory.Deferred,
            "Library artist metadata queue after HTTP readiness.");
        services.AddSingleton<DeezSpoTag.Web.Services.LyricsRefreshQueueService>();
        AddDeferredHostedService<DeezSpoTag.Web.Services.LyricsRefreshQueueService>(
            services,
            StartupWorkerCategory.Deferred,
            "Lyrics refresh queue after HTTP readiness.");
        services.AddSingleton<DeezSpoTag.Web.Services.LibrarySpotifyArtistQueueService.Dependencies>(sp =>
            new DeezSpoTag.Web.Services.LibrarySpotifyArtistQueueService.Dependencies
            {
                CacheRefresh = sp.GetRequiredService<DeezSpoTag.Web.Services.ArtistMetadataCacheRefreshService>(),
                Repository = sp.GetRequiredService<DeezSpoTag.Services.Library.LibraryRepository>(),
                CacheRepository = sp.GetRequiredService<DeezSpoTag.Services.Library.ArtistPageCacheRepository>(),
                SpotifyArtistService = sp.GetRequiredService<DeezSpoTag.Web.Services.SpotifyArtistService>(),
                PathfinderMetadataClient = sp.GetRequiredService<DeezSpoTag.Web.Services.SpotifyPathfinderMetadataClient>(),
                SettingsService = sp.GetRequiredService<DeezSpoTag.Services.Settings.DeezSpoTagSettingsService>(),
                ConfigStore = sp.GetRequiredService<DeezSpoTag.Web.Services.LibraryConfigStore>(),
                Environment = sp.GetRequiredService<IWebHostEnvironment>()
        });
        services.AddSingleton<DeezSpoTag.Web.Services.LibrarySpotifyArtistQueueService>();
        AddDeferredHostedService<DeezSpoTag.Web.Services.LibrarySpotifyArtistQueueService>(
            services,
            StartupWorkerCategory.Deferred,
            "Spotify artist metadata queue after HTTP readiness.");
        services.AddSingleton<DeezSpoTag.Web.Services.ArtistMetadataProviderGate>(provider =>
            new DeezSpoTag.Web.Services.ArtistMetadataProviderGate(provider.GetRequiredService<ILogger<DeezSpoTag.Web.Services.ArtistMetadataProviderGate>>()));
        services.AddSingleton<DeezSpoTag.Web.Services.ArtistArtworkCatalogService>();
        services.AddSingleton<DeezSpoTag.Web.Services.ArtistMediaExtrasCacheService>();
        services.AddSingleton<DeezSpoTag.Web.Services.ArtistMetadataCacheRefreshService>();
        services.AddSingleton<DeezSpoTag.Web.Services.ArtistMetadataUpdaterService>();
        services.AddSingleton<DeezSpoTag.Web.Services.ArtistMetadataAutomationCoordinator>();
        AddDeferredHostedService<DeezSpoTag.Web.Services.ArtistMetadataAutomationCoordinator>(
            services,
            StartupWorkerCategory.Deferred,
            "Coordinated artist metadata cache and target schedules after HTTP readiness.");
        services.AddSingleton<DeezSpoTag.Services.Library.MixService>();
        services.AddSingleton<DeezSpoTag.Services.Library.RadioService>();
        services.AddSingleton<DeezSpoTag.Web.Services.LibraryRecommendationService.LibraryRecommendationCollaborators>(sp =>
            new DeezSpoTag.Web.Services.LibraryRecommendationService.LibraryRecommendationCollaborators
            {
                Pathfinder = sp.GetRequiredService<DeezSpoTag.Web.Services.SpotifyPathfinderMetadataClient>(),
                SpotifyMetadata = sp.GetRequiredService<DeezSpoTag.Web.Services.SpotifyMetadataService>(),
                SpotifyArtists = sp.GetRequiredService<DeezSpoTag.Web.Services.SpotifyArtistService>(),
                ArtistAliases = sp.GetRequiredService<DeezSpoTag.Services.Library.ArtistAliasService>(),
                Repository = sp.GetRequiredService<DeezSpoTag.Services.Library.LibraryRepository>(),
                ShazamRecognitionService = sp.GetRequiredService<DeezSpoTag.Web.Services.ShazamRecognitionService>(),
                ShazamDiscoveryService = sp.GetRequiredService<DeezSpoTag.Web.Services.ShazamDiscoveryService>(),
                DeezerClient = sp.GetRequiredService<DeezSpoTag.Integrations.Deezer.DeezerClient>(),
                DeezerGatewayService = sp.GetRequiredService<DeezSpoTag.Integrations.Deezer.DeezerGatewayService>(),
                TrackIdentityResolver = sp.GetRequiredService<DeezSpoTag.Services.Download.Identity.ITrackIdentityResolver>(),
                DedupeService = sp.GetRequiredService<DeezSpoTag.Services.Download.DownloadDedupeService>(),
                Settings = sp.GetRequiredService<DeezSpoTag.Services.Settings.DeezSpoTagSettingsService>(),
                SpotifyRecommendations = sp.GetRequiredService<DeezSpoTag.Web.Services.SpotifyRecommendationService>(),
                TidalCatalog = sp.GetRequiredService<DeezSpoTag.Integrations.Tidal.TidalCatalogClient>(),
                PlatformIdentities = sp.GetRequiredService<DeezSpoTag.Web.Services.PlatformTrackIdentityResolver>()
            });
        services.AddSingleton<DeezSpoTag.Web.Services.LibraryRecommendationService>();
        services.AddSingleton<DeezSpoTag.Web.Services.LibraryRecommendationAutomationHostedService>();
        AddDeferredHostedService<DeezSpoTag.Web.Services.LibraryRecommendationAutomationHostedService>(
            services,
            StartupWorkerCategory.Deferred,
            "Library recommendation automation after HTTP readiness.");
        services.AddSingleton<DeezSpoTag.Web.Services.PlexHistoryImportService>();
        services.AddSingleton<DeezSpoTag.Web.Services.JellyfinHistoryImportService>();
        services.AddSingleton<DeezSpoTag.Web.Services.NavidromeHistoryImportService>();
        services.AddSingleton<DeezSpoTag.Web.Services.MelodayRemoteLibraryCatalog>();
        services.AddSingleton<DeezSpoTag.Web.Services.VibeAnalysisSettingsStore>();
        services.AddSingleton<DeezSpoTag.Web.Services.Audiomack.AudiomackVibeMetadataService>();
        services.AddSingleton<DeezSpoTag.Web.Services.Audiomack.IAudiomackVibeMetadataService>(sp => sp.GetRequiredService<DeezSpoTag.Web.Services.Audiomack.AudiomackVibeMetadataService>());
        services.AddSingleton<DeezSpoTag.Web.Services.Vibe.EmbeddedVibeMetadataReader>();
        services.AddSingleton<DeezSpoTag.Web.Services.SonicAnalysisSettingsStore>();
        services.AddSingleton<DeezSpoTag.Web.Services.SonicAnalysisService>();
        services.AddSonicSimilarity();
        services.AddMelodayDj();
        services.AddSingleton<DeezSpoTag.Web.Services.TrackAnalysisBackgroundService>();
        AddDeferredHostedService<DeezSpoTag.Web.Services.TrackAnalysisBackgroundService>(
            services,
            StartupWorkerCategory.Deferred,
            "Track analysis background queue after HTTP readiness.");
        services.AddSingleton<DeezSpoTag.Web.Services.VibeMatchService>();
        services.AddSingleton<DeezSpoTag.Web.Services.LastFmTagService>();
        services.AddSingleton<DeezSpoTag.Web.Services.MoodMixPreferencesStore>();
        services.AddSingleton<DeezSpoTag.Web.Services.MoodBucketService>();
        services.AddSingleton<DeezSpoTag.Web.Services.MoodBucketBackgroundService>();
        AddDeferredHostedService<DeezSpoTag.Web.Services.MoodBucketBackgroundService>(
            services,
            StartupWorkerCategory.Deferred,
            "Mood bucket background processing after HTTP readiness.");
        services.AddSingleton<DeezSpoTag.Web.Services.MoodMixService>();
        services.AddSingleton<DeezSpoTag.Services.Download.DownloadDedupeService>();
        services.AddSingleton<DeezSpoTag.Web.Services.DownloadOrchestrationService>();
        services.AddSingleton<DeezSpoTag.Services.Download.Shared.IDownloadQueueExecutionGate>(
            sp => sp.GetRequiredService<DeezSpoTag.Web.Services.DownloadOrchestrationService>());
        if (DeezSpoTag.Web.Services.BackgroundAutomationPolicy.IsEnabled(configuration, "DownloadOrchestration"))
        {
            AddDeferredHostedService<DeezSpoTag.Web.Services.DownloadOrchestrationService>(
                services,
                StartupWorkerCategory.Deferred,
                "Download orchestration after HTTP readiness.");
        }
        services.AddSingleton<DeezSpoTag.Web.Services.DuplicateCleanerService>();
        RegisterStartupWorker<DeezSpoTag.Web.Services.DuplicateCleanerService>(
            services,
            StartupWorkerCategory.Manual,
            "Duplicate cleanup only when requested by the user or API.");
        services.AddSingleton<DeezSpoTag.Web.Services.QualityScannerService>();
        RegisterStartupWorker<DeezSpoTag.Web.Services.QualityScannerService>(
            services,
            StartupWorkerCategory.Manual,
            "Quality scanner manual runs only when requested by the user or API.");
        services.AddSingleton<DeezSpoTag.Web.Services.QualityScannerAutomationHostedService>();
        AddDeferredHostedService<DeezSpoTag.Web.Services.QualityScannerAutomationHostedService>(
            services,
            StartupWorkerCategory.Deferred,
            "Quality scanner automation after HTTP readiness.");
        services.Configure<DeezSpoTag.Web.Services.MelodayOptions>(configuration.GetSection("Meloday"));
        services.AddSingleton<DeezSpoTag.Web.Services.MelodayCollaborators>();
        services.AddSingleton<DeezSpoTag.Web.Services.AppVersionInfo>();
        services.AddSingleton<DeezSpoTag.Web.Services.Updates.UpdateCheckService>();
        services.AddSingleton<DeezSpoTag.Web.Services.Updates.UpdateCheckHostedService>();
        AddDeferredHostedService<DeezSpoTag.Web.Services.Updates.UpdateCheckHostedService>(
            services,
            StartupWorkerCategory.Deferred,
            "Release check for the configured branch after HTTP readiness.");
        services.AddHttpClient("PublicApiUpdates", client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("DeezSpoTag-PublicApiUpdates");
        });
        services.AddSingleton<DeezSpoTag.Web.Services.Updates.PublicApiUpdateService>();
        services.AddSingleton<DeezSpoTag.Web.Services.Updates.PublicApiUpdateHostedService>();
        AddDeferredHostedService<DeezSpoTag.Web.Services.Updates.PublicApiUpdateHostedService>(
            services,
            StartupWorkerCategory.Deferred,
            "Public download API definition update check after HTTP readiness.");
        services.AddSingleton<DeezSpoTag.Web.Services.MelodayService>();
        services.AddSingleton<DeezSpoTag.Web.Services.MelodaySettingsStore>();
        services.AddSingleton<DeezSpoTag.Web.Services.MelodayRunStateStore>();
        services.AddSingleton<DeezSpoTag.Web.Services.MelodayArtworkPool>();
        services.AddSingleton<DeezSpoTag.Web.Services.MelodayArtworkAssignments>();
        services.AddSingleton<DeezSpoTag.Web.Services.MelodayCoverComposer>();
        services.AddSingleton<DeezSpoTag.Web.Services.MelodayHostedService>();
        AddDeferredHostedService<DeezSpoTag.Web.Services.MelodayHostedService>(
            services,
            StartupWorkerCategory.Deferred,
            "Meloday automation after HTTP readiness.");
        // There is deliberately no Meloday DJ hosted service. A DJ is resolved inside
        // MelodyService's existing generation, so it has no cadence of its own and
        // nothing to schedule: adding one would give the same playlist two independent
        // triggers and two chances to disagree about which DJ filled it.
        services.AddSingleton<DeezSpoTag.Web.Services.PlexMetadataRefreshService>();
        AddDeferredHostedService<DeezSpoTag.Web.Services.PlexMetadataRefreshService>(
            services,
            StartupWorkerCategory.Deferred,
            "Plex metadata refresh after HTTP readiness.");
    }

    static void RegisterDeezerServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<DeezSpoTag.Integrations.Deezer.DeezerClient>();
        services.AddSingleton<DeezSpoTag.Integrations.Deezer.DeezerSessionManager>(sp =>
            new DeezSpoTag.Integrations.Deezer.DeezerSessionManager(
                sp.GetRequiredService<ILogger<DeezSpoTag.Integrations.Deezer.DeezerSessionManager>>(),
                () => sp.GetRequiredService<DeezSpoTag.Services.Settings.DeezSpoTagSettingsService>().LoadSettings()));
        services.AddSingleton<DeezSpoTag.Integrations.Deezer.DeezerGatewayService>(sp =>
        {
            var service = new DeezSpoTag.Integrations.Deezer.DeezerGatewayService(
                sp.GetRequiredService<ILogger<DeezSpoTag.Integrations.Deezer.DeezerGatewayService>>());
            service.SetSessionManager(sp.GetRequiredService<DeezSpoTag.Integrations.Deezer.DeezerSessionManager>());
            return service;
        });
        services.AddSingleton<DeezSpoTag.Integrations.Deezer.DeezerApiService>(sp =>
        {
            var service = new DeezSpoTag.Integrations.Deezer.DeezerApiService(
                sp.GetRequiredService<ILogger<DeezSpoTag.Integrations.Deezer.DeezerApiService>>());
            service.SetSessionManager(sp.GetRequiredService<DeezSpoTag.Integrations.Deezer.DeezerSessionManager>());
            return service;
        });

        services.AddHttpClient("DeezerClient")
            .ConfigurePrimaryHttpMessageHandler(() =>
            {
                var handler = new HttpClientHandler
                {
                    UseCookies = false,
                    AllowAutoRedirect = true,
                    MaxAutomaticRedirections = 10,
                    SslProtocols = DeezSpoTag.Services.Utils.TlsPolicy.GetSslProtocols(configuration),
                    ClientCertificateOptions = ClientCertificateOption.Manual,
                    PreAuthenticate = false,
                    UseDefaultCredentials = false,
                    AutomaticDecompression = DecompressionMethods.GZip |
                                             DecompressionMethods.Deflate |
                                             DecompressionMethods.Brotli,
                    MaxConnectionsPerServer = 100
                };
                DeezSpoTag.Services.Utils.TlsPolicy.ApplyIfAllowed(handler, configuration);
                return handler;
            })
            .ConfigureHttpClient(client =>
            {
                client.Timeout = TimeSpan.FromMinutes(30);
                client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (X11; Linux x86_64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/79.0.3945.130 Safari/537.36");
                client.DefaultRequestHeaders.Add("Accept", "*/*");
                client.DefaultRequestHeaders.Add("Accept-Encoding", "gzip, deflate, br");
                client.DefaultRequestHeaders.Add("Accept-Language", "en-US,en;q=0.9");
                client.DefaultRequestHeaders.Add("Connection", "keep-alive");
            });

        services.AddHttpClient("DeezerDownload")
            .ConfigurePrimaryHttpMessageHandler(() =>
            {
                var handler = new HttpClientHandler
                {
                    UseCookies = false,
                    SslProtocols = DeezSpoTag.Services.Utils.TlsPolicy.GetSslProtocols(configuration),
                    MaxConnectionsPerServer = 10
                };
                DeezSpoTag.Services.Utils.TlsPolicy.ApplyIfAllowed(handler, configuration);
                return handler;
            });
    }

        /// <summary>
        /// Whether a schema failure is the kind that should leave the app running rather than
        /// block startup. A migration that could not apply, a locked or unreadable database, a
        /// column that still needs adding: all recoverable, and a user cannot fix a server that
        /// will not boot. A fault the process cannot continue through is deliberately excluded so
        /// this never becomes a blanket catch.
        /// </summary>
        static bool IsRecoverableSchemaFailure(Exception ex)
            => ex is Microsoft.Data.Sqlite.SqliteException
               or IOException
               or InvalidOperationException
               or UnauthorizedAccessException
               or TimeoutException
               or NotSupportedException;

    static async Task InitializeApplicationAsync(WebApplication app)
    {
        using var scope = app.Services.CreateScope();
        var startupState = scope.ServiceProvider.GetRequiredService<DeezSpoTag.Web.Services.StartupStateService>();
        var dbService = scope.ServiceProvider.GetRequiredService<DeezSpoTag.Services.Library.LibraryDbService>();
          try
          {
              await dbService.EnsureSchemaAsync();
              RecordStartupCheckpoint(startupState, app.Logger, "schema ensured");
          }
          catch (Exception ex) when (IsRecoverableSchemaFailure(ex))
          {
              // The app must still start. Refusing to boot over a schema problem turns a
              // recoverable issue - a migration that did not apply, a column that needs
              // adding - into a server that is simply down and cannot be used or diagnosed.
              // The failure is reported loudly and startup continues; the features that need
              // the missing schema fail on their own rather than taking the app with them.
              app.Logger.LogError(
                  ex,
                  "Library schema could not be fully applied. Starting in a degraded state; "
                  + "playlist sync and watchlist features may not work until this is resolved.");
              RecordStartupCheckpoint(startupState, app.Logger, "schema ensure FAILED: " + ex.Message);
          }

        // Wire the static alias gateway used by non-DI download components.
        DeezSpoTag.Services.Library.ArtistAliasGateway.Configure(
            scope.ServiceProvider.GetRequiredService<DeezSpoTag.Services.Library.ArtistAliasService>());
        await RunStartupMigrationsAsync(scope.ServiceProvider, app.Logger);

        var configStore = scope.ServiceProvider.GetRequiredService<DeezSpoTag.Web.Services.LibraryConfigStore>();
        configStore.ClearLogs();

        var playlistCoverService = scope.ServiceProvider.GetRequiredService<DeezSpoTag.Web.Services.PlaylistCoverService>();
        await playlistCoverService.LogStartupStatusAsync();

        var identityDb = scope.ServiceProvider.GetRequiredService<AppIdentityDbContext>();
        await identityDb.Database.EnsureCreatedAsync();

        await EnforceIdentityStartupStateAsync(scope.ServiceProvider);
        RecordStartupCheckpoint(startupState, app.Logger, "identity ensured");

        // Import any pre-existing genre-normalization preferences into Genre
        // Intelligence, then prime the cache the synchronous tag-writing paths read.
        // Awaited here so those paths never have to reach the database themselves.
        var genreNormalization = scope.ServiceProvider
            .GetService<DeezSpoTag.Services.Genre.GenreNormalizationProvider>();
        if (genreNormalization is not null)
        {
            var settingsService = scope.ServiceProvider
                .GetRequiredService<DeezSpoTag.Services.Settings.DeezSpoTagSettingsService>();
            await genreNormalization.MigrateAndPrimeAsync(
                settingsService.ReadLegacyGenreNormalizationForMigration(),
                app.Lifetime.ApplicationStopping);
            RecordStartupCheckpoint(startupState, app.Logger, "genre normalization ready");
        }

        // Repair stored comma-joined list aggregates after the normalization
        // migrations and before any hosted tagging worker starts (this method is
        // awaited before app.Run()). The repair is one transaction over both
        // lists plus its marker, so a failure leaves the previous state whole and
        // the next start retries; it never lets a worker learn from a half repair.
        var personalGenre = scope.ServiceProvider.GetService<DeezSpoTag.Web.Services.PersonalGenreService>();
        if (personalGenre is not null)
        {
            try
            {
                await personalGenre.RepairCommaJoinedListsAsync(app.Lifetime.ApplicationStopping);
                RecordStartupCheckpoint(startupState, app.Logger, "genre comma-list repair ready");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                app.Logger.LogWarning(
                    ex,
                    "Genre comma-list repair did not complete. Both stored lists are either unchanged "
                    + "or fully repaired together, because the repair and its marker share one transaction. "
                    + "An uncommitted repair retries on the next start; committed changes reach the "
                    + "tag writers through the next normalization revision check.");
            }
        }
    }

    static async Task RunStartupMigrationsAsync(IServiceProvider services, ILogger logger)
    {
        try
        {
            var migrationService = services.GetRequiredService<DeezSpoTag.Web.Services.TagSettingsMigrationService>();
            await migrationService.MigrateAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Tagging settings migration failed.");
        }
    }

    static async Task EnforceIdentityStartupStateAsync(IServiceProvider services)
    {
        var hostEnvironment = services.GetRequiredService<IHostEnvironment>();
        var loginConfig = services.GetRequiredService<IOptions<LoginConfiguration>>().Value;
        var userManager = services.GetRequiredService<UserManager<AppUser>>();
        var logger = services.GetRequiredService<ILogger<Program>>();
        const bool isSingleUserMode = true;
        var bootstrapUserFromEnvironment = Environment.GetEnvironmentVariable("DEEZSPOTAG_BOOTSTRAP_USER");
        var bootstrapPassFromEnvironment = Environment.GetEnvironmentVariable("DEEZSPOTAG_BOOTSTRAP_PASS");
        var seedUsername = loginConfig.Username;
        var seedPassword = string.Empty;
        var seedEnabled = loginConfig.EnableSeeding;

        // Bootstrap credentials must come from environment variables outside Development.
        if (hostEnvironment.IsDevelopment())
        {
            seedPassword = loginConfig.Password;
        }
        else if (!string.IsNullOrWhiteSpace(loginConfig.Password))
        {
            logger.LogWarning(
                "Ignoring LoginConfiguration:Password in non-development environment. Use DEEZSPOTAG_BOOTSTRAP_PASS.");
            seedEnabled = false;
        }

        if (string.IsNullOrWhiteSpace(seedUsername) || string.IsNullOrWhiteSpace(seedPassword))
        {
            seedUsername = bootstrapUserFromEnvironment ?? seedUsername;
            seedPassword = bootstrapPassFromEnvironment ?? seedPassword;
            if (!string.IsNullOrWhiteSpace(seedUsername) && !string.IsNullOrWhiteSpace(seedPassword))
            {
                seedEnabled = true;
            }
        }

        // Do not auto-reset passwords just because bootstrap env vars are present.
        // Bootstrap creds are for first-run seeding; explicit reset must be opt-in.
        var resetPasswordOnSeed = loginConfig.ResetPasswordOnSeed;

        if (seedEnabled &&
            !string.IsNullOrWhiteSpace(seedUsername) &&
            !string.IsNullOrWhiteSpace(seedPassword))
        {
            await EnsureSeedUserAsync(
                userManager,
                logger,
                loginConfig,
                isSingleUserMode,
                seedUsername,
                seedPassword,
                resetPasswordOnSeed);
        }

        await RemoveDuplicatePasswordClaimsAsync(userManager, logger, seedUsername, seedPassword);

        if (isSingleUserMode)
        {
            var hasBootstrapCredentials = !string.IsNullOrWhiteSpace(seedUsername) &&
                                          !string.IsNullOrWhiteSpace(seedPassword);
            if (!hasBootstrapCredentials && !await userManager.Users.AnyAsync())
            {
                throw new InvalidOperationException(
                    "Single-user mode requires an initial account. Configure LoginConfiguration Username/Password " +
                    "or set DEEZSPOTAG_BOOTSTRAP_USER and DEEZSPOTAG_BOOTSTRAP_PASS before startup.");
            }

            await EnforceSingleUserModeAsync(userManager, logger, loginConfig, bootstrapUserFromEnvironment);
        }
    }

    static async Task EnsureSeedUserAsync(
        UserManager<AppUser> userManager,
        ILogger logger,
        LoginConfiguration loginConfig,
        bool isSingleUserMode,
        string seedUsername,
        string seedPassword,
        bool resetPasswordOnSeed)
    {
        var normalizedSeedUserName = userManager.NormalizeName(seedUsername);
        var existing = await userManager.Users
            .OrderBy(u => u.Id)
            .FirstOrDefaultAsync(u => u.NormalizedUserName == normalizedSeedUserName);
        if (existing != null)
        {
            if (resetPasswordOnSeed)
            {
                await EnsureSeedUserPasswordAsync(userManager, logger, existing, seedPassword);
            }

            return;
        }

        if (isSingleUserMode && await userManager.Users.AnyAsync())
        {
            logger.LogWarning(
                "Single-user mode skipped bootstrap user creation for '{SeedUser}' because an ASP.NET Identity account already exists.",
                seedUsername);
            return;
        }

        existing = new AppUser { UserName = seedUsername, EmailConfirmed = true };
        var result = await userManager.CreateAsync(existing, seedPassword);
        if (result.Succeeded && loginConfig.RequirePasswordChange)
        {
            await userManager.AddClaimAsync(existing, new Claim("must_change_password", "true"));
        }

        if (!result.Succeeded)
        {
            return;
        }

        await userManager.SetLockoutEnabledAsync(existing, true);
        await userManager.SetLockoutEndDateAsync(existing, null);
        await userManager.ResetAccessFailedCountAsync(existing);
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("Bootstrap user '{User}' created and lockout cleared.", seedUsername);
        }
    }

    static async Task EnsureSeedUserPasswordAsync(
        UserManager<AppUser> userManager,
        ILogger logger,
        AppUser user,
        string seedPassword)
    {
        if (string.IsNullOrWhiteSpace(seedPassword))
        {
            return;
        }

        var hasPassword = await userManager.HasPasswordAsync(user);
        if (hasPassword && await userManager.CheckPasswordAsync(user, seedPassword))
        {
            await userManager.SetLockoutEnabledAsync(user, true);
            await userManager.SetLockoutEndDateAsync(user, null);
            await userManager.ResetAccessFailedCountAsync(user);
            return;
        }

        IdentityResult result;
        if (hasPassword)
        {
            var resetToken = await userManager.GeneratePasswordResetTokenAsync(user);
            result = await userManager.ResetPasswordAsync(user, resetToken, seedPassword);
        }
        else
        {
            result = await userManager.AddPasswordAsync(user, seedPassword);
        }

        if (!result.Succeeded)
        {
            logger.LogWarning(
                "Bootstrap credential password reset failed for '{UserName}' ({UserId}): {Errors}",
                user.UserName ?? UnknownValue,
                user.Id,
                string.Join("; ", result.Errors.Select(e => e.Description)));
            return;
        }

        await userManager.SetLockoutEnabledAsync(user, true);
        await userManager.SetLockoutEndDateAsync(user, null);
        await userManager.ResetAccessFailedCountAsync(user);
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Bootstrap credential password enforced for '{UserName}' ({UserId}).",
                user.UserName ?? UnknownValue,
                user.Id);
        }
    }

    static async Task RemoveDuplicatePasswordClaimsAsync(
        UserManager<AppUser> userManager,
        ILogger logger,
        string? seedUsername,
        string? seedPassword)
    {
        var hasSeedCredentials = !string.IsNullOrWhiteSpace(seedUsername) &&
                                 !string.IsNullOrWhiteSpace(seedPassword);
        var normalizedSeedUserNameForCleanup = hasSeedCredentials
            ? userManager.NormalizeName(seedUsername)
            : null;

        var allIdentityUsers = await userManager.Users
            .OrderBy(u => u.Id)
            .ToListAsync();
        foreach (var identityUser in allIdentityUsers)
        {
            await CleanupUserMustChangeClaimsAsync(
                userManager,
                logger,
                identityUser,
                hasSeedCredentials,
                normalizedSeedUserNameForCleanup,
                seedPassword);
        }
    }

    static async Task CleanupUserMustChangeClaimsAsync(
        UserManager<AppUser> userManager,
        ILogger logger,
        AppUser identityUser,
        bool hasSeedCredentials,
        string? normalizedSeedUserNameForCleanup,
        string? seedPassword)
    {
        var claims = await userManager.GetClaimsAsync(identityUser);
        var mustChangeClaims = claims
            .Where(c => c.Type == "must_change_password")
            .ToList();
        var duplicateMustChangeClaims = mustChangeClaims
            .Skip(1)
            .ToList();
        foreach (var duplicateClaim in duplicateMustChangeClaims)
        {
            await userManager.RemoveClaimAsync(identityUser, duplicateClaim);
        }

        if (duplicateMustChangeClaims.Count > 0)
        {
            logger.LogWarning(
                "Removed {DuplicateCount} duplicate must_change_password claims for '{UserName}'.",
                duplicateMustChangeClaims.Count,
                identityUser.UserName ?? identityUser.Id);
        }

        if (mustChangeClaims.Count == 0 || !hasSeedCredentials)
        {
            return;
        }

        var hasSeedUserName = string.Equals(
            identityUser.NormalizedUserName,
            normalizedSeedUserNameForCleanup,
            StringComparison.Ordinal);
        var hasSeedPassword = await userManager.CheckPasswordAsync(identityUser, seedPassword!);
        if (hasSeedUserName && hasSeedPassword)
        {
            return;
        }

        foreach (var mustChangeClaim in mustChangeClaims)
        {
            await userManager.RemoveClaimAsync(identityUser, mustChangeClaim);
        }

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Removed stale must_change_password claim(s) for '{UserName}' because credentials no longer match seeded defaults.",
                identityUser.UserName ?? identityUser.Id);
        }
    }

    static async Task EnforceSingleUserModeAsync(
        UserManager<AppUser> userManager,
        ILogger logger,
        LoginConfiguration loginConfig,
        string? bootstrapUserFromEnvironment)
    {
        var explicitCanonicalUserName = ResolveExplicitCanonicalUserName(loginConfig, bootstrapUserFromEnvironment);
        var orderedUsers = await LoadOrderedUsersAsync(userManager);
        var canonicalUser = ResolveExplicitCanonicalUser(userManager, orderedUsers, logger, explicitCanonicalUserName);
        if (canonicalUser == null && string.IsNullOrWhiteSpace(explicitCanonicalUserName))
        {
            orderedUsers = await ClearPolicyLockoutsAsync(userManager, orderedUsers, logger);
        }

        canonicalUser ??= ResolveCanonicalFallbackUser(orderedUsers);
        if (canonicalUser == null)
        {
            LogDeferredSingleUserMode(logger, orderedUsers.Count);
            return;
        }

        await EnsureCanonicalUserSignInEnabledAsync(userManager, canonicalUser);
        var deletedUsers = await DeleteNonCanonicalUsersAsync(userManager, canonicalUser, logger);
        LogSingleUserModeEnforcement(logger, canonicalUser, deletedUsers);
    }

    static string? ResolveExplicitCanonicalUserName(LoginConfiguration loginConfig, string? bootstrapUserFromEnvironment)
    {
        if (!string.IsNullOrWhiteSpace(bootstrapUserFromEnvironment))
        {
            return bootstrapUserFromEnvironment;
        }

        return loginConfig.EnableSeeding ? loginConfig.Username : null;
    }

    static async Task<List<AppUser>> LoadOrderedUsersAsync(UserManager<AppUser> userManager)
        => await userManager.Users
            .OrderBy(u => u.Id)
            .ToListAsync();

    static AppUser? ResolveExplicitCanonicalUser(
        UserManager<AppUser> userManager,
        List<AppUser> orderedUsers,
        ILogger logger,
        string? explicitCanonicalUserName)
    {
        if (string.IsNullOrWhiteSpace(explicitCanonicalUserName))
        {
            return null;
        }

        var normalizedCanonicalUserName = userManager.NormalizeName(explicitCanonicalUserName);
        var canonicalUser = orderedUsers.FirstOrDefault(u => u.NormalizedUserName == normalizedCanonicalUserName);
        if (canonicalUser == null)
        {
            logger.LogWarning(
                "Single-user identity mode has explicit canonical username '{CanonicalUserName}', but that account does not exist.",
                explicitCanonicalUserName);
        }

        return canonicalUser;
    }

    static async Task<List<AppUser>> ClearPolicyLockoutsAsync(
        UserManager<AppUser> userManager,
        List<AppUser> orderedUsers,
        ILogger logger)
    {
        if (orderedUsers.Count <= 1)
        {
            return orderedUsers;
        }

        var policyLockThreshold = DateTimeOffset.UtcNow.AddYears(50);
        var policyLockedUsers = orderedUsers
            .Where(u => u.LockoutEnabled &&
                        u.LockoutEnd.HasValue &&
                        u.LockoutEnd.Value > policyLockThreshold)
            .ToList();
        if (policyLockedUsers.Count == 0)
        {
            return orderedUsers;
        }

        foreach (var policyLocked in policyLockedUsers)
        {
            await EnsureCanonicalUserSignInEnabledAsync(userManager, policyLocked);
        }

        logger.LogWarning(
            "Single-user identity mode cleared {Count} long-duration lockout(s) because no explicit canonical username is configured.",
            policyLockedUsers.Count);

        return await LoadOrderedUsersAsync(userManager);
    }

    static AppUser? ResolveCanonicalFallbackUser(List<AppUser> orderedUsers)
    {
        static bool IsSignInEnabled(AppUser user)
            => !user.LockoutEnabled ||
               !user.LockoutEnd.HasValue ||
               user.LockoutEnd.Value <= DateTimeOffset.UtcNow;

        var activeUsers = orderedUsers.Where(IsSignInEnabled).ToList();
        if (activeUsers.Count > 0)
        {
            return activeUsers[0];
        }

        return orderedUsers.Count > 0 ? orderedUsers[0] : null;
    }

    static void LogDeferredSingleUserMode(ILogger logger, int userCount)
    {
        if (userCount == 0)
        {
            logger.LogInformation("Single-user identity mode is enabled but no ASP.NET Identity account exists yet.");
            return;
        }

        logger.LogWarning(
            "Single-user identity mode found {UserCount} ASP.NET Identity account(s) with no explicit canonical username. Lockout enforcement is deferred until the next successful login.",
            userCount);
    }

    static async Task EnsureCanonicalUserSignInEnabledAsync(UserManager<AppUser> userManager, AppUser user)
    {
        await userManager.SetLockoutEnabledAsync(user, true);
        await userManager.SetLockoutEndDateAsync(user, null);
        await userManager.ResetAccessFailedCountAsync(user);
    }

    static async Task<int> DeleteNonCanonicalUsersAsync(
        UserManager<AppUser> userManager,
        AppUser canonicalUser,
        ILogger logger)
    {
        var otherUsers = await userManager.Users
            .Where(u => u.Id != canonicalUser.Id)
            .ToListAsync();
        var deletedUsers = 0;
        foreach (var other in otherUsers)
        {
            var deleteResult = await userManager.DeleteAsync(other);
            if (deleteResult.Succeeded)
            {
                deletedUsers++;
                continue;
            }

            logger.LogWarning(
                "Failed to delete non-canonical ASP.NET Identity account '{UserName}' ({UserId}): {Errors}",
                other.UserName ?? UnknownValue,
                other.Id,
                string.Join("; ", deleteResult.Errors.Select(e => e.Description)));
        }

        return deletedUsers;
    }

    static void LogSingleUserModeEnforcement(ILogger logger, AppUser canonicalUser, int deletedUsers)
    {
        if (deletedUsers > 0)
        {
            logger.LogWarning(
                "Single-user identity mode active. Canonical account is '{CanonicalUser}' ({CanonicalId}); deleted {DeletedCount} additional ASP.NET Identity account(s).",
                canonicalUser.UserName ?? UnknownValue,
                canonicalUser.Id,
                deletedUsers);
            return;
        }

        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Single-user identity mode active. Canonical account is '{CanonicalUser}' ({CanonicalId}) and no additional ASP.NET Identity accounts were found to delete.",
                canonicalUser.UserName ?? UnknownValue,
                canonicalUser.Id);
        }
    }

}
