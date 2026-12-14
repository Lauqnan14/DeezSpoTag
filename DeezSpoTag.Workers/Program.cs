using DeezSpoTag.Workers;
using DeezSpoTag.Services.Download;
using DeezSpoTag.Services.Extensions;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Integrations.Qobuz;
using DeezSpoTag.Services.Utils;

var contentRoot = ResolveContentRoot();
var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = args,
    ContentRootPath = contentRoot
});

// Always load worker-local appsettings so worker toggles do not depend on Web appsettings.
var workerSettingsPath = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
var workerEnvSettingsPath = Path.Combine(
    AppContext.BaseDirectory,
    $"appsettings.{builder.Environment.EnvironmentName}.json");
builder.Configuration.AddJsonFile(workerSettingsPath, optional: true, reloadOnChange: true);
builder.Configuration.AddJsonFile(workerEnvSettingsPath, optional: true, reloadOnChange: true);

var dataDir = AppDataPathResolver.EnsureConfiguredDataAndConfigRoots(AppDataPathResolver.GetDefaultWorkersDataDir());
Directory.CreateDirectory(dataDir);
AppDataPathResolver.ConsolidateLegacySettingsCopies(
    dataDir,
    AppDataPathResolver.GetLegacySettingsDataRoots(contentRoot, AppContext.BaseDirectory));
builder.Configuration["DataDirectory"] = dataDir;

var libraryDbPath = AppDataPathResolver.ResolveDbPathStrict(
    dataDir,
    "library",
    "deezspotag.db");
var libraryConnectionString = $"Data Source={libraryDbPath}";
builder.Configuration["ConnectionStrings:Library"] = libraryConnectionString;
Environment.SetEnvironmentVariable("LIBRARY_DB", libraryConnectionString);

var queueDbPath = AppDataPathResolver.ResolveDbPathStrict(
    dataDir,
    "queue",
    "queue.db");
var queueConnectionString = $"Data Source={queueDbPath}";
builder.Configuration["ConnectionStrings:Queue"] = queueConnectionString;
Environment.SetEnvironmentVariable("QUEUE_DB", queueConnectionString);

var enableContentSync = builder.Configuration.GetValue("Workers:ContentSync:Enabled", true);
var enableRealtimeLibraryScanner = builder.Configuration.GetValue("Workers:RealtimeLibraryScanner:Enabled", true);

// Add worker services
Console.WriteLine(enableContentSync
    ? "ℹ️  Workers.ContentSync is handled by the Web host and is not registered in Workers."
    : "ℹ️  Workers.ContentSync disabled by configuration.");

// Workers.FileTagging was removed: the durable retag queue had no producers anywhere
// in the codebase (nothing ever enqueued a job), so the worker only ever polled an
// empty queue.db. The durable-queue design lives in git history if it is ever wanted.

builder.Services.AddDeezSpoTagServices();
builder.Services.Configure<QobuzApiConfig>(builder.Configuration.GetSection("Qobuz"));
builder.Services.AddScoped<DeezSpoTag.Integrations.Deezer.DeezerSessionManager>(sp =>
    new DeezSpoTag.Integrations.Deezer.DeezerSessionManager(
        sp.GetRequiredService<ILogger<DeezSpoTag.Integrations.Deezer.DeezerSessionManager>>(),
        () => sp.GetRequiredService<DeezSpoTag.Services.Settings.DeezSpoTagSettingsService>().LoadSettings()));
builder.Services.AddScoped<DeezSpoTag.Integrations.Deezer.DeezerApiService>(sp =>
{
    var service = new DeezSpoTag.Integrations.Deezer.DeezerApiService(
        sp.GetRequiredService<ILogger<DeezSpoTag.Integrations.Deezer.DeezerApiService>>());
    service.SetSessionManager(sp.GetRequiredService<DeezSpoTag.Integrations.Deezer.DeezerSessionManager>());
    return service;
});
builder.Services.AddScoped<DeezSpoTag.Integrations.Deezer.DeezerGatewayService>();
builder.Services.AddScoped<DeezSpoTag.Integrations.Deezer.DeezerClient>();
builder.Services.AddScoped<DeezSpoTag.Services.Download.AuthenticatedDeezerService>();
builder.Services.AddDownloadEngine();
// The worker host writes downloaded tags too, so it reads the same effective
// vocabulary and Original name preferences as the web and API hosts.
builder.Services.AddSingleton<DeezSpoTag.Services.Genre.PersonalGenreStore>();
builder.Services.AddSingleton<DeezSpoTag.Services.Genre.GenreNormalizationProvider>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DeezSpoTag.Services.Genre.GenreNormalizationProvider>());
builder.Services.AddSingleton<AudioQualitySignalAnalyzer>();
builder.Services.AddSingleton<ArtistAliasService>();
builder.Services.AddSingleton<DeezSpoTag.Services.Download.Shared.IDownloadQueueExecutionGate, WorkerDownloadQueueExecutionGate>();

if (enableRealtimeLibraryScanner)
{
    Console.WriteLine("ℹ️  Workers.RealtimeLibraryScanner requires Web host services and is disabled in Workers host.");
}
else
{
    Console.WriteLine("ℹ️  Workers.RealtimeLibraryScanner disabled by configuration.");
}

builder.Services.AddHostedService<DeezSpoTag.Services.Download.Shared.DeezSpoTagQueueBackgroundService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DeezSpoTag.Services.Download.Shared.PostDownloadTaskScheduler>());
builder.Services.AddSingleton<DeezSpoTag.Services.Download.Shared.ZarzSignedSessionCoordinator>();
builder.Services.AddSingleton<DeezSpoTag.Services.Download.Qobuz.IQobuzDownloadService, DeezSpoTag.Services.Download.Qobuz.QobuzDownloadService>();
builder.Services.AddSingleton<DeezSpoTag.Services.Download.Qobuz.QobuzEngineProcessor>();
builder.Services.AddSingleton<DeezSpoTag.Services.Download.Tidal.TidalDownloadService>();
builder.Services.AddSingleton<DeezSpoTag.Services.Download.Tidal.TidalEngineProcessor>();
builder.Services.AddSingleton<DeezSpoTag.Services.Download.Amazon.IAmazonDownloadService, DeezSpoTag.Services.Download.Amazon.AmazonDownloadService>();
builder.Services.AddSingleton<DeezSpoTag.Services.Download.Amazon.AmazonEngineProcessor>();
builder.Services.AddSingleton<DeezSpoTag.Services.Download.Apple.IAppleDownloadService, DeezSpoTag.Services.Download.Apple.AppleDownloadService>();
builder.Services.AddSingleton<DeezSpoTag.Services.Download.Apple.AppleWebPlaybackClient>();
builder.Services.AddSingleton<DeezSpoTag.Services.Download.Apple.AppleKeyService>();
builder.Services.AddSingleton<DeezSpoTag.Services.Download.Apple.AppleHlsDownloader>();
builder.Services.AddSingleton<DeezSpoTag.Services.Download.Apple.AppleExternalToolRunner>();
builder.Services.AddSingleton<DeezSpoTag.Services.Download.Apple.AppleWidevineCdm>();
builder.Services.AddSingleton<DeezSpoTag.Services.Download.Apple.AppleWidevineLicenseClient>();
builder.Services.AddSingleton<DeezSpoTag.Services.Download.Apple.AppleEngineProcessor>();

var host = builder.Build();

using (var startupScope = host.Services.CreateScope())
{
    var normalization = startupScope.ServiceProvider
        .GetRequiredService<DeezSpoTag.Services.Genre.GenreNormalizationProvider>();
    var settingsService = startupScope.ServiceProvider
        .GetRequiredService<DeezSpoTag.Services.Settings.DeezSpoTagSettingsService>();
    await normalization.MigrateAndPrimeAsync(
        settingsService.ReadLegacyGenreNormalizationForMigration(),
        host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping);
}

// Wire the static alias gateway used by non-DI download components.
DeezSpoTag.Services.Library.ArtistAliasGateway.Configure(
    host.Services.GetRequiredService<DeezSpoTag.Services.Library.ArtistAliasService>());

Console.WriteLine("🚀 DeezSpoTag Workers starting...");

await host.RunAsync();

static string ResolveContentRoot()
{
    var baseDir = AppContext.BaseDirectory;
    var candidate = Path.GetFullPath(Path.Join(baseDir, "..", "..", "..", "..", "DeezSpoTag.Web"));
    if (Directory.Exists(candidate))
    {
        return candidate;
    }

    return Directory.GetCurrentDirectory();
}
