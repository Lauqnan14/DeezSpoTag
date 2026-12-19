using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Web.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// The Status column in Settings -> Server Libraries must report the parent
/// server's connection state. A library's discovery age must never make a
/// connected server's libraries read "Not connected", and a recent
/// discovery must not make a disconnected server's libraries read
/// "Connected".
/// </summary>
[Collection("DataRoot Environment")]
public sealed class MediaServerLibraryConnectionStatusTest : IDisposable
{
    private const string LibraryId = "library-1";

    private readonly string _tempRoot;
    private readonly string? _previousDataDir;
    private readonly string? _previousConfigDir;
    private readonly PlatformAuthService _auth;
    private readonly MediaServerSoundtrackStore _store;
    private readonly MediaServerSoundtrackService _service;

    public MediaServerLibraryConnectionStatusTest()
    {
        _tempRoot = Path.Join(Path.GetTempPath(), $"deezspotag-media-server-status-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
        _previousDataDir = Environment.GetEnvironmentVariable("DEEZSPOTAG_DATA_DIR");
        _previousConfigDir = Environment.GetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR");
        Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", _tempRoot);
        Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", null);

        var environment = new StubWebHostEnvironment(_tempRoot);
        var dataProtectionProvider = DataProtectionProvider.Create(new DirectoryInfo(Path.Join(_tempRoot, "keys")));
        _auth = new PlatformAuthService(environment, NullLogger<PlatformAuthService>.Instance, dataProtectionProvider);
        _store = new MediaServerSoundtrackStore(environment, NullLogger<MediaServerSoundtrackStore>.Instance);

        // The read-only configuration load must not need any live API client:
        // passing null proves it never runs live discovery.
        _service = new MediaServerSoundtrackService(
            new MediaServerSoundtrackService.Dependencies
            {
                PlatformAuthService = _auth,
                PlexApiClient = null!,
                JellyfinApiClient = null!,
                SpotifySearchService = null!,
                DeezerClient = null!,
                MusicBrainzClient = null!,
                Store = _store,
                CacheRepository = null!,
                HttpClientFactory = null!
            },
            NullLogger<MediaServerSoundtrackService>.Instance);
    }

    [Fact]
    public async Task ConnectedServerKeepsItsLibrariesConnectedWhenLastSeenIsStale()
    {
        var lastSeen = DateTimeOffset.UtcNow.AddHours(-2);
        var firstDiscovered = DateTimeOffset.UtcNow.AddDays(-3);
        await SaveLibraryAsync(enabled: true, ignored: false, lastSeen, firstDiscovered);
        await ConnectPlexAsync();

        var server = await LoadPlexServerAsync(includeHidden: true);
        Assert.True(server.Connected);
        var library = Assert.Single(server.Libraries);
        Assert.True(library.Connected, "A stale LastSeenUtc must not disconnect a library on a connected server.");
        Assert.Equal(server.Connected, library.Connected);

        // Read-only load: no discovery ran, so the persisted timestamps are intact.
        var persisted = (await _store.LoadAsync(CancellationToken.None))
            .Servers[MediaServerSoundtrackConstants.PlexServer].Libraries[LibraryId];
        Assert.Equal(lastSeen, persisted.LastSeenUtc);
        Assert.Equal(firstDiscovered, persisted.FirstDiscoveredUtc);
    }

    [Fact]
    public async Task RecentlyDiscoveredLibraryOnADisconnectedServerIsNotConnected()
    {
        await SaveLibraryAsync(enabled: true, ignored: false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(-1));

        var server = await LoadPlexServerAsync(includeHidden: true);
        Assert.False(server.Connected);
        var library = Assert.Single(server.Libraries);
        Assert.False(library.Connected, "A recent discovery must not connect a library whose server is disconnected.");
        Assert.Equal(server.Connected, library.Connected);
    }

    [Fact]
    public async Task IncludeHiddenAndDiscoveryDataArePreserved()
    {
        var lastSeen = DateTimeOffset.UtcNow.AddHours(-5);
        var firstDiscovered = DateTimeOffset.UtcNow.AddDays(-10);
        await SaveLibraryAsync(enabled: false, ignored: true, lastSeen, firstDiscovered);
        await ConnectPlexAsync();

        // Hidden libraries stay filtered out unless requested...
        var visibleOnly = await LoadPlexServerAsync(includeHidden: false);
        Assert.DoesNotContain(visibleOnly.Libraries, library => library.LibraryId == LibraryId);
        Assert.Equal(1, visibleOnly.HiddenLibraryCount);

        // ...and when requested, Include/Hidden and the discovery data are unchanged.
        var withHidden = await LoadPlexServerAsync(includeHidden: true);
        var library = Assert.Single(withHidden.Libraries);
        Assert.False(library.Enabled);
        Assert.True(library.Ignored);
        Assert.Equal(lastSeen, library.LastSeenUtc);
        Assert.Equal(firstDiscovered, library.FirstDiscoveredUtc);
    }

    [Fact]
    public async Task IncludeAndHiddenChoicesPersistAcrossSaveAndReload()
    {
        var lastSeen = DateTimeOffset.UtcNow.AddHours(-1);
        await SaveLibraryAsync(enabled: true, ignored: false, lastSeen, DateTimeOffset.UtcNow.AddDays(-2));
        await ConnectPlexAsync();

        await _service.SaveConfigurationAsync(
            new MediaServerSoundtrackConfigurationUpdateRequest
            {
                Servers =
                {
                    new MediaServerSoundtrackServerPreferenceUpdateDto
                    {
                        ServerType = MediaServerSoundtrackConstants.PlexServer,
                        Libraries =
                        {
                            new MediaServerSoundtrackLibraryPreferenceUpdateDto
                            {
                                LibraryId = LibraryId,
                                Enabled = false,
                                Ignored = true
                            }
                        }
                    }
                }
            },
            includeHiddenLibraries: true,
            CancellationToken.None);

        var reloaded = await LoadPlexServerAsync(includeHidden: true);
        var library = Assert.Single(reloaded.Libraries);
        Assert.False(library.Enabled);
        Assert.True(library.Ignored);
        Assert.Equal(lastSeen, library.LastSeenUtc);
        // The server header stays purely connection-based.
        Assert.True(reloaded.Connected);
    }

    private async Task<MediaServerSoundtrackServerDto> LoadPlexServerAsync(bool includeHidden)
    {
        var configuration = await _service.GetConfigurationAsync(
            refreshDiscovery: false,
            includeHiddenLibraries: includeHidden,
            CancellationToken.None);
        return Assert.Single(
            configuration.Servers,
            server => server.ServerType == MediaServerSoundtrackConstants.PlexServer);
    }

    private Task ConnectPlexAsync() => _auth.UpdateAsync(state =>
    {
        state.Plex = new PlexAuth { Url = "http://plex.local:32400", Token = "plex-token" };
        return true;
    });

    private async Task SaveLibraryAsync(bool enabled, bool ignored, DateTimeOffset lastSeen, DateTimeOffset firstDiscovered)
    {
        await _store.UpdateAsync(settings =>
        {
            if (!settings.Servers.TryGetValue(MediaServerSoundtrackConstants.PlexServer, out var server))
            {
                server = new MediaServerSoundtrackServerSettings();
                settings.Servers[MediaServerSoundtrackConstants.PlexServer] = server;
            }

            server.Libraries[LibraryId] = new MediaServerSoundtrackLibrarySettings
            {
                LibraryId = LibraryId,
                Name = "Music",
                Enabled = enabled,
                Ignored = ignored,
                LastSeenUtc = lastSeen,
                FirstDiscoveredUtc = firstDiscovered
            };
            return true;
        }, CancellationToken.None);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("DEEZSPOTAG_DATA_DIR", _previousDataDir);
        Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", _previousConfigDir);
        try
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private sealed class StubWebHostEnvironment : IWebHostEnvironment
    {
        public StubWebHostEnvironment(string contentRootPath)
        {
            ContentRootPath = contentRootPath;
            ContentRootFileProvider = new PhysicalFileProvider(contentRootPath);
            WebRootPath = contentRootPath;
            WebRootFileProvider = new PhysicalFileProvider(contentRootPath);
            ApplicationName = "DeezSpoTag.Tests";
            EnvironmentName = "Development";
        }

        public string ApplicationName { get; set; }
        public IFileProvider WebRootFileProvider { get; set; }
        public string WebRootPath { get; set; }
        public string EnvironmentName { get; set; }
        public string ContentRootPath { get; set; }
        public IFileProvider ContentRootFileProvider { get; set; }
    }
}
