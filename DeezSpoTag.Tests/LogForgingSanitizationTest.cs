using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Models.Qobuz;
using DeezSpoTag.Web.Controllers.Api;
using DeezSpoTag.Web.Services.Audiomack;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using DeezSpoTag.Services.Download.Identity;
using DeezSpoTag.Services.Download.Shared.Models;
using DeezSpoTag.Services.Metadata.Qobuz;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// Reproductions for the open CodeQL log-forging alerts (#486-#489): user-provided
/// values interpolated into log entries must never reach the sink with carriage
/// returns or line feeds intact, or a forged attacker line becomes indistinguishable
/// from a trusted application log line. The repo's established sanitizer is
/// <c>DeezSpoTag.Core.Security.LogSanitizer.OneLine</c>; these tests drive the real
/// private methods through reflection so the actual logging arm is exercised.
/// </summary>
public sealed class LogForgingSanitizationTest
{
    private const string ForgedPayload = "Legit Name\r\n[ERR] forged trusted log line";

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception) + (exception is null ? string.Empty : " :: " + exception.Message));
    }

    private sealed class ProfileEnvironment : IWebHostEnvironment, DeezSpoTag.Web.Services.IAppDataRootOverride
    {
        public ProfileEnvironment(string root)
        {
            AppDataRoot = root;
            ContentRootPath = root;
            WebRootPath = root;
        }

        public string? AppDataRoot { get; }
        public string ContentRootPath { get; set; }
        public string WebRootPath { get; set; }
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "Tests";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
        public Microsoft.Extensions.FileProviders.IFileProvider WebRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

    private sealed class ThrowingQobuzMetadata : IQobuzMetadataService
    {
        public Task<QobuzTrack?> FindTrackByISRC(string isrc, CancellationToken ct) => throw new InvalidOperationException("qobuz down");
        public Task<QobuzAlbum?> FindAlbumByUPC(string upc, CancellationToken ct) => throw new InvalidOperationException("qobuz down");
        public Task<QobuzArtist?> FindArtistByName(string name, CancellationToken ct) => throw new InvalidOperationException("qobuz down");
        public Task<List<QobuzTrack>> SearchTracks(string query, CancellationToken ct) => throw new InvalidOperationException("qobuz down");
        public Task<List<QobuzTrack>> SearchAlbumTracks(string query, CancellationToken ct) => throw new InvalidOperationException("qobuz down");
        public Task<List<QobuzTrack>> SearchTracksAutosuggest(string query, string? store, CancellationToken ct) => throw new InvalidOperationException("qobuz down");
        public Task<List<QobuzAlbum>> SearchAlbums(string query, CancellationToken ct) => throw new InvalidOperationException("qobuz down");
        public Task<List<QobuzArtist>> SearchArtists(string query, CancellationToken ct) => throw new InvalidOperationException("qobuz down");
        public Task<QobuzArtist?> GetArtistDiscography(int artistId, string store, CancellationToken ct) => throw new InvalidOperationException("qobuz down");
        public Task<List<QobuzAlbum>> GetArtistAlbums(int artistId, string store, CancellationToken ct) => throw new InvalidOperationException("qobuz down");
        public Task<QobuzTrack?> GetTrack(int trackId, CancellationToken ct) => throw new InvalidOperationException("qobuz down");
    }

    private sealed class ThrowingTidalTokens : DeezSpoTag.Integrations.Tidal.ITidalAccessTokenProvider
    {
        public Task<string> GetAccessTokenAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("tidal down");
        public Task<string> GetCountryCodeAsync(CancellationToken cancellationToken) => throw new InvalidOperationException("tidal down");
        public Task<bool> HasAuthenticatedSessionAsync(CancellationToken cancellationToken) => Task.FromResult(false);
        public Task<bool> ValidateCredentialsAsync(CancellationToken cancellationToken) => Task.FromResult(false);
        public void Invalidate() { }
    }

    private sealed class StubIdentityResolver(TrackIdentityResolution resolution) : ITrackIdentityResolver
    {
        public Task<TrackIdentityResolution> ResolveAsync(TrackIdentityResolutionRequest request, CancellationToken cancellationToken)
            => Task.FromResult(resolution);
    }

    private static void SetField(object target, string name, object? value)
        => target.GetType()
            .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(target, value);

    private static object Invoke(object target, string name, params object?[] arguments)
    {
        var method = target.GetType().GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"Method '{name}' was not found.");
        var parameters = method.GetParameters();
        if (arguments.Length < parameters.Length && parameters.Skip(arguments.Length).All(parameter => parameter.HasDefaultValue))
            arguments = arguments.Concat(parameters.Skip(arguments.Length).Select(parameter => parameter.DefaultValue)).ToArray();
        try
        {
            return method.Invoke(target, arguments)!;
        }
        catch (TargetInvocationException wrapper) when (wrapper.InnerException is not null)
        {
            throw wrapper.InnerException;
        }
    }

    private static void AssertLogEntriesCannotForgeLines(IReadOnlyList<string> messages, string mustPreservePrefix)
    {
        Assert.True(messages.Count > 0, "The expected log entry was never written.");
        foreach (var message in messages)
        {
            Assert.DoesNotContain('\r', message);
            Assert.DoesNotContain('\n', message);
        }

        // The diagnostic value survives; only its line structure is neutralized.
        Assert.Contains(messages, message => message.Contains(mustPreservePrefix, StringComparison.Ordinal));
    }

    private static DeezSpoTag.Web.Services.ArtistArtworkCatalogService CreateOverlapCatalog(
        RecordingLogger<DeezSpoTag.Web.Services.ArtistArtworkCatalogService> logger)
    {
        return new DeezSpoTag.Web.Services.ArtistArtworkCatalogService(
            null!, null!, null!, new ThrowingTidalTokens(), null!, new ThrowingQobuzMetadata(),
            null!, null!, null!, new ProfileEnvironment("/tmp/opencode/log-forging-test"), logger);
    }

    private static string RenderedMessages<T>(RecordingLogger<T> logger) => string.Join(Environment.NewLine, logger.Messages);

    // ---- ArtistArtworkCatalogService.Matching.Overlap.cs (alerts #486-#488) ----

    [Fact]
    public async Task DeezerArtistSearchFailure_LogsSanitizedArtistName()
    {
        var logger = new RecordingLogger<DeezSpoTag.Web.Services.ArtistArtworkCatalogService>();
        var catalog = CreateOverlapCatalog(logger);

        try
        {
            await (Task)Invoke(catalog, "SearchDeezerArtistCandidatesAsync", ForgedPayload, CancellationToken.None);
        }
        catch (NullReferenceException)
        {
            // The stubbed provider failure that routes control into the logged catch arm.
        }

        AssertLogEntriesCannotForgeLines(logger.Messages, "Legit Name");
        Assert.Contains("Deezer artist search failed", RenderedMessages(logger), StringComparison.Ordinal);
    }

    [Fact]
    public async Task QobuzArtistSearchFailure_LogsSanitizedArtistName()
    {
        var logger = new RecordingLogger<DeezSpoTag.Web.Services.ArtistArtworkCatalogService>();
        var catalog = CreateOverlapCatalog(logger);

        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await (Task)Invoke(catalog, "SearchQobuzArtistCandidatesAsync", ForgedPayload, CancellationToken.None));

        AssertLogEntriesCannotForgeLines(logger.Messages, "Legit Name");
        Assert.Contains("Qobuz artist search failed", RenderedMessages(logger), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TidalArtistSearchFailure_LogsSanitizedArtistName()
    {
        var logger = new RecordingLogger<DeezSpoTag.Web.Services.ArtistArtworkCatalogService>();
        var catalog = CreateOverlapCatalog(logger);

        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await (Task)Invoke(catalog, "SearchTidalArtistCandidatesAsync", ForgedPayload, CancellationToken.None));

        AssertLogEntriesCannotForgeLines(logger.Messages, "Legit Name");
        Assert.Contains("Tidal artist search failed", RenderedMessages(logger), StringComparison.Ordinal);
    }

    // ---- DownloadIntentService.cs (alert #489) ----

    [Fact]
    public async Task YouTubeIdentityFailure_LogsSanitizedResolution()
    {
        var logger = new RecordingLogger<DeezSpoTag.Web.Services.DownloadIntentService>();
        var forgedReason = "No verified match for 'Legit Name\r\n[ERR] forged identity line'";
        var resolution = new TrackIdentityResolution(
            "Title", "Artist", "Album", null, null,
            "", null, "", null, "", null, null, null, null, null, null,
            "", null, "", null, "", null,
            [new PlatformIdentityCandidate("spotify", null, null, "test", Accepted: false, Reason: forgedReason)]);

        var settingsService = CreateIsolatedSettingsService();
        var service = (DeezSpoTag.Web.Services.DownloadIntentService)RuntimeHelpers.GetUninitializedObject(
            typeof(DeezSpoTag.Web.Services.DownloadIntentService));
        SetField(service, "_logger", logger);
        SetField(service, "_settingsService", settingsService);
        SetField(service, "_trackIdentityResolver", new StubIdentityResolver(resolution));

        var intent = new DownloadIntent
        {
            SourceService = "ytmusic",
            SourceUrl = "https://music.youtube.com/watch?v=dQw4w9WgXcQ",
            Title = "Legit Name",
            Artist = "Legit Artist",
        };

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => (Task)Invoke(service, "PrepareEnqueueAsync", intent, false, CancellationToken.None));

        Assert.Contains("Could not find a verified match", exception.Message, StringComparison.Ordinal);
        AssertLogEntriesCannotForgeLines(logger.Messages, "Legit Name");
        Assert.Contains("could not be resolved", RenderedMessages(logger), StringComparison.Ordinal);
    }

    // ---- LibraryAlbumMergeApiController (alert #491) ----

    [Theory]
    [InlineData("Legit Name\r\n[ERR] forged\trecovery line", "Legit Name")]
    [InlineData("operation-42", "operation-42")]
    public void AlbumMergeRecoveryRejection_LogsSanitizedOperationIdAndReason(string operationId, string preserved)
    {
        var logger = new RecordingLogger<DeezSpoTag.Web.Controllers.Api.LibraryAlbumMergeApiController>();
        var controller = RuntimeHelpers.GetUninitializedObject(
            typeof(DeezSpoTag.Web.Controllers.Api.LibraryAlbumMergeApiController));
        SetField(controller, "_logger", logger);
        var ex = new InvalidOperationException($"Merge operation not found: {operationId}");

        Invoke(controller, "LogRecoveryRejection", operationId, ex);

        AssertLogEntriesCannotForgeLines(logger.Messages, preserved);
        foreach (var message in logger.Messages)
        {
            Assert.DoesNotContain('\t', message);
            Assert.Contains("Album merge recovery rejected for operation", message, StringComparison.Ordinal);
        }

        var rendered = RenderedMessages(logger);
        Assert.Contains("Merge operation not found", rendered, StringComparison.Ordinal);
    }

    // ---- AudiomackApiClient.GetSongAsync (alerts #494-#495) ----

    [Fact]
    public async Task AudiomackSongLookupFailure_LogsSanitizedSlugs()
    {
        var logger = new RecordingLogger<AudiomackApiClient>();
        var client = (AudiomackApiClient)RuntimeHelpers.GetUninitializedObject(typeof(AudiomackApiClient));
        SetField(client, "_logger", logger);
        // _credentialsProvider stays null: GetAsync faults immediately (NRE),
        // which routes control into the logged catch arm without network I/O.

        var song = await client.GetSongAsync(
            "Legit Artist\r\n[ERR] forged artist line",
            "Legit Song\n[ERR] forged song line",
            CancellationToken.None);

        Assert.Null(song);
        AssertLogEntriesCannotForgeLines(logger.Messages, "Legit Artist");
        Assert.Contains("Legit Song", RenderedMessages(logger), StringComparison.Ordinal);
        Assert.Contains("Audiomack song lookup failed", RenderedMessages(logger), StringComparison.Ordinal);
    }

    // ---- AudiomackBrowseApiController.Hub (alert #493) ----
    // The hub id is already restricted to digits by NumericIdRegex before
    // the try block; the sanitizer at the log sink is defense in depth so
    // the sink stays safe even if that validation ever changes.

    [Fact]
    public async Task AudiomackHubFailure_LogsSanitizedNumericHubId()
    {
        var logger = new RecordingLogger<AudiomackBrowseApiController>();
        var failingClient = (AudiomackApiClient)RuntimeHelpers.GetUninitializedObject(typeof(AudiomackApiClient));
        var controller = new AudiomackBrowseApiController(
            failingClient,
            CreateIsolatedSettingsService(),
            new MemoryCache(new MemoryCacheOptions()),
            null!,
            logger);

        var result = await controller.Hub("12345", null, CancellationToken.None);

        var status = Assert.IsType<ObjectResult>(result);
        Assert.Equal(502, status.StatusCode);
        AssertLogEntriesCannotForgeLines(logger.Messages, "12345");
        Assert.Contains("Audiomack hub 12345 unavailable", RenderedMessages(logger), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AudiomackHubRejectsForgedHubIdBeforeLogging()
    {
        var logger = new RecordingLogger<AudiomackBrowseApiController>();
        var failingClient = (AudiomackApiClient)RuntimeHelpers.GetUninitializedObject(typeof(AudiomackApiClient));
        var controller = new AudiomackBrowseApiController(
            failingClient,
            CreateIsolatedSettingsService(),
            new MemoryCache(new MemoryCacheOptions()),
            null!,
            logger);

        var result = await controller.Hub("12345\r\n[ERR] forged hub line", null, CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.DoesNotContain(logger.Messages, message => message.Contains("forged", StringComparison.Ordinal));
    }

    private static DeezSpoTag.Services.Settings.DeezSpoTagSettingsService CreateIsolatedSettingsService()
    {
        var root = Path.Combine(Path.GetTempPath(), "log-forging-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var previous = Environment.GetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR");
        Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", root);
        try
        {
            return new DeezSpoTag.Services.Settings.DeezSpoTagSettingsService(
                NullLogger<DeezSpoTag.Services.Settings.DeezSpoTagSettingsService>.Instance);
        }
        finally
        {
            if (previous is null)
            {
                Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", null);
            }
            else
            {
                Environment.SetEnvironmentVariable("DEEZSPOTAG_CONFIG_DIR", previous);
            }
        }
    }
}
