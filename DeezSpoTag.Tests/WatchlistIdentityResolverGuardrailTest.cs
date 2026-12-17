using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Core.Models.Settings;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

[Xunit.Collection("Settings Config Isolation")]
public sealed class WatchlistIdentityResolverGuardrailTest
{
    [Fact]
    public async System.Threading.Tasks.Task AmbiguousMissingFiles_CountsInputWithoutInventingShazamOrQuarantineEffects()
    {
        var fixture = new WatchlistRunCoordinatorHardeningTest();
        await fixture.InitializeAsync();
        try
        {
            var repository = fixture.MeasurementTestServices.GetRequiredService<LibraryRepository>();
            var resolver = new WatchlistLocalIdentityResolver(repository, null!, null!, null!,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<WatchlistLocalIdentityResolver>.Instance);
            var input = new LibraryRepository.LibraryExistenceInput(null, "Synthetic", "Fixture", 180000);
            var initial = new LibraryRepository.LocalTrackIdentityResult(null, "ambiguous", "review", new long[] { 991, 992 });
            var logger = new WatchlistRunCoordinatorHardeningTest.ListLogger<WatchlistLocalIdentityResolver>();
            using (var measurement = WatchlistPerformanceMeasurement.Start(logger, "spotify", "ambiguous"))
            {
                var result = await resolver.ResolveAsync(input, initial, System.Threading.CancellationToken.None);
                Assert.True(result.IsAmbiguous);
                measurement.SetOutcome("completed");
            }
            var fields = Assert.Single(logger.Entries).Fields!;
            Assert.Equal(1L, fields["ambiguous_track_count"]);
            Assert.Equal(0L, fields["shazam_recognition_count"]);
            Assert.Equal(0L, fields["quarantine_attempt_count"]);
        }
        finally { await fixture.DisposeAsync(); }
    }

    [Fact]
    public async System.Threading.Tasks.Task AmbiguousIdentity_RateLimitDoesNotNegativeCacheAndRetriesAfterCooldown()
    {
        var fixture = new WatchlistRunCoordinatorHardeningTest();
        await fixture.InitializeAsync();
        try
        {
            var repository = fixture.MeasurementTestServices.GetRequiredService<LibraryRepository>();
            var profile = fixture.MeasurementTestServices.GetRequiredService<AutoTagProfileResolutionService>();
            var folder = Assert.Single(await repository.GetFoldersAsync());
            var audioPaths = new[]
            {
                Path.Join(folder.RootPath, "first.flac"),
                Path.Join(folder.RootPath, "second.flac")
            };
            Directory.CreateDirectory(folder.RootPath);
            foreach (var path in audioPaths)
                await File.WriteAllTextAsync(path, "fixture audio");

            var scan = new LocalTrackScanDto(
                "Fixture Artist", "Fixture Album", "Fixture Song", audioPaths[0],
                "Fixture Song", "Fixture Artist", "Fixture Album", "Fixture Artist",
                null, null, null, null, null, null, 180000, null, null, null,
                null, null, null, null, null, null, null, null, null, null,
                Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(),
                Array.Empty<string>(), Array.Empty<LocalTrackOtherTag>(),
                1, 1, 180000, null, null, "flac", 1000, 48000, 24, 2, 4, "stereo",
                null, null, null, null, null, null, null, null, null, null, null, null);
            await repository.IngestLocalScanAsync(
                await repository.GetFoldersAsync(),
                [new LocalArtistScanDto("Fixture Artist", null)],
                [new LocalAlbumScanDto("Fixture Artist", "Fixture Album", null, [folder.DisplayName], false)],
                [scan, scan with { FilePath = audioPaths[1], Title = "Fixture Song (alternate)" }],
                pruneMissingArtists: true);
            var ids = new[]
            {
                (await repository.GetTrackIdForFilePathAsync(audioPaths[0]))!.Value,
                (await repository.GetTrackIdForFilePathAsync(audioPaths[1]))!.Value
            };
            Assert.Equal(2, ids.Distinct().Count());
            Assert.Equal(2, (await repository.GetLocalTrackResolutionCandidatesAsync(ids)).Count);
            var initial = new LibraryRepository.LocalTrackIdentityResult(null, "ambiguous", "review", ids);
            var input = new LibraryRepository.LibraryExistenceInput(null, "Fixture Song", "Fixture Artist", 180000);

            var script = Path.Join(folder.RootPath, "Tools", "shazam_port", "recognize.py");
            Directory.CreateDirectory(Path.GetDirectoryName(script)!);
            await File.WriteAllTextAsync(script, """
                import json,pathlib,sys
                marker=pathlib.Path(__file__).with_name('attempts.txt')
                with marker.open('a') as log: log.write('attempt\n')
                if pathlib.Path(__file__).with_name('rate-limit').exists():
                    print(json.dumps({'ok':False,'rateLimited':True,'error':'HTTP 429 from Shazam'}))
                    sys.exit(1)
                print(json.dumps({'ok':True,'matched':False}))
                """);
            var marker = Path.Join(Path.GetDirectoryName(script)!, "rate-limit");
            await File.WriteAllTextAsync(marker, "");
            using var shazam = new ShazamRecognitionService(
                new ResolverWebHostEnvironment(folder.RootPath), null!, NullLogger<ShazamRecognitionService>.Instance);
            var resolver = new WatchlistLocalIdentityResolver(
                repository, shazam, profile, null!, NullLogger<WatchlistLocalIdentityResolver>.Instance);
            var attempts = Path.Join(Path.GetDirectoryName(script)!, "attempts.txt");

            await resolver.ResolveAsync(input, initial, System.Threading.CancellationToken.None);
            Assert.Single(File.ReadAllLines(attempts));
            Assert.All((await repository.GetShazamTrackCacheByTrackIdsAsync(ids)).Values,
                entry => Assert.Equal("pending", entry.Status));

            // While throttled, even the other candidate must not launch a subprocess or cache a miss.
            await resolver.ResolveAsync(input, initial, System.Threading.CancellationToken.None);
            Assert.Single(File.ReadAllLines(attempts));
            Assert.All((await repository.GetShazamTrackCacheByTrackIdsAsync(ids)).Values,
                entry => Assert.Equal("pending", entry.Status));

            File.Delete(marker);
            typeof(ShazamRecognitionService).GetField("_rateLimitedUntilUtc", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(shazam, DateTimeOffset.UtcNow.AddSeconds(-1));
            await resolver.ResolveAsync(input, initial, System.Threading.CancellationToken.None);
            Assert.Equal(5, File.ReadAllLines(attempts).Length); // One 429, then two windows per file.
            var cached = await repository.GetShazamTrackCacheByTrackIdsAsync(ids);
            Assert.Equal(2, cached.Count);
            Assert.All(cached.Values, entry => Assert.Equal("no_match", entry.Status));

            await resolver.ResolveAsync(input, initial, System.Threading.CancellationToken.None);
            Assert.Equal(5, File.ReadAllLines(attempts).Length); // Verified misses are negative cached.
        }
        finally { await fixture.DisposeAsync(); }
    }

    private sealed class ResolverWebHostEnvironment(string contentRootPath) : IWebHostEnvironment
    {
        public string ContentRootPath { get; set; } = contentRootPath;
        public string WebRootPath { get; set; } = contentRootPath;
        public string ApplicationName { get; set; } = "Tests";
        public string EnvironmentName { get; set; } = "Development";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }

    [Fact]
    public async System.Threading.Tasks.Task UnambiguousIdentity_LeavesEffectCountersZeroAndDoesNotNeedDiagnosticScope()
    {
        var resolver = new WatchlistLocalIdentityResolver(null!, null!, null!, null!,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<WatchlistLocalIdentityResolver>.Instance);
        var input = new LibraryRepository.LibraryExistenceInput(null, "Synthetic", "Fixture", 180000);
        var initial = new LibraryRepository.LocalTrackIdentityResult(1, "exact", "verified", new long[] { 1 });
        var logger = new WatchlistRunCoordinatorHardeningTest.ListLogger<WatchlistLocalIdentityResolver>();
        using (var measurement = WatchlistPerformanceMeasurement.Start(logger, "spotify", "identity"))
        {
            Assert.Same(initial, await resolver.ResolveAsync(input, initial, System.Threading.CancellationToken.None));
            measurement.SetOutcome("completed");
        }
        var fields = Assert.Single(logger.Entries).Fields!;
        Assert.Equal(0L, fields["ambiguous_track_count"]);
        Assert.Equal(0L, fields["shazam_recognition_count"]);
        Assert.Equal(0L, fields["quarantine_attempt_count"]);
        Assert.Same(initial, await resolver.ResolveAsync(input, initial, System.Threading.CancellationToken.None));
    }

    [Fact]
    public void YouTubeMembership_RequiresExactVideoUrlAndUsesExistingIntent()
    {
        var candidate = new PlaylistTrackCandidate("abcdefghijk", null, "", "", "", null, null, null, Array.Empty<string>(), SourceUrl: "https://music.youtube.com/watch?v=abcdefghijk");
        Assert.True(PlaylistCandidateContract.IsResolvable("ytmusic", candidate));
        Assert.False(PlaylistCandidateContract.IsResolvable("ytmusic", candidate with { SourceUrl = "https://music.youtube.com/watch?v=lmnopqrstuv" }));
        var method = typeof(WatchlistEngine).GetMethod("BuildWatchDownloadIntentFromCandidate", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var intent = (DeezSpoTag.Services.Download.Shared.Models.DownloadIntent)method.Invoke(null, ["ytmusic", candidate])!;
        Assert.Equal("ytmusic", intent.SourceService); Assert.Equal(candidate.SourceUrl, intent.SourceUrl);
        Assert.Empty(intent.DeezerId); Assert.Empty(intent.SpotifyId); Assert.Empty(intent.QobuzId); Assert.Empty(intent.TidalId);
    }

    [Fact]
    public void Ambiguous_identity_uses_one_shazam_assisted_ranker_in_required_order()
    {
        var source = File.ReadAllText(Path.Join(
            FindSourceRoot(),
            "DeezSpoTag.Web",
            "Services",
            "WatchlistLocalIdentityResolver.cs"));

        Assert.Contains("if (!initial.IsAmbiguous", source, StringComparison.Ordinal);
        Assert.Contains("_shazam.RecognizeAttemptAsync", source, StringComparison.Ordinal);
        Assert.Contains("GetShazamTrackCacheByTrackIdsAsync", source, StringComparison.Ordinal);
        Assert.Contains(".OrderByDescending(static candidate => candidate.SourceIdentityScore)", source, StringComparison.Ordinal);
        Assert.Contains(".ThenByDescending(static candidate => candidate.VariantScore)", source, StringComparison.Ordinal);
        Assert.Contains(".ThenByDescending(static candidate => candidate.ReleaseScore)", source, StringComparison.Ordinal);
        Assert.Contains(".ThenByDescending(static candidate => candidate.Candidate.QualityRank)", source, StringComparison.Ordinal);
        Assert.Contains(".ThenByDescending(static candidate => candidate.ProfileTagScore)", source, StringComparison.Ordinal);
        Assert.Contains(".ThenByDescending(static candidate => candidate.Candidate.MetadataRichness)", source, StringComparison.Ordinal);
        Assert.Contains(".ThenBy(static candidate => candidate.Candidate.TrackId)", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Confirmed_duplicates_use_existing_enhancement_quarantine_and_preserve_release_variants()
    {
        var sourceRoot = FindSourceRoot();
        var resolver = File.ReadAllText(Path.Join(
            sourceRoot,
            "DeezSpoTag.Web",
            "Services",
            "WatchlistLocalIdentityResolver.cs"));
        var organizer = File.ReadAllText(Path.Join(
            sourceRoot,
            "DeezSpoTag.Web",
            "Services",
            "AutoTagLibraryOrganizer.cs"));

        Assert.Contains("ResolveRecordingIdentity(duplicate)", resolver, StringComparison.Ordinal);
        Assert.Contains("duplicate.Candidate.Album", resolver, StringComparison.Ordinal);
        Assert.Contains("ResolveDuplicatesFolderName", resolver, StringComparison.Ordinal);
        Assert.Contains("_libraryOrganizer.QuarantineConfirmedDuplicateAsync", resolver, StringComparison.Ordinal);
        Assert.Contains("AddLocalDuplicateResolutionEventAsync", resolver, StringComparison.Ordinal);
        Assert.Contains("MoveAssociatedDuplicateSidecarsToQuarantine", organizer, StringComparison.Ordinal);
        Assert.DoesNotContain("File.Delete", resolver, StringComparison.Ordinal);
    }

    [Fact]
    public void Shazam_cache_is_bound_to_the_exact_file_and_retains_cross_platform_identity()
    {
        var sourceRoot = FindSourceRoot();
        var resolver = File.ReadAllText(Path.Join(
            sourceRoot,
            "DeezSpoTag.Web",
            "Services",
            "WatchlistLocalIdentityResolver.cs"));
        var schema = File.ReadAllText(Path.Join(
            sourceRoot,
            "DeezSpoTag.Services",
            "Library",
            "Schema",
            "library.sql"));

        Assert.Contains("cache.FilePath", resolver, StringComparison.Ordinal);
        Assert.Contains("cache.FileSize == file.Length", resolver, StringComparison.Ordinal);
        Assert.Contains("cache.FileModifiedUtc", resolver, StringComparison.Ordinal);
        Assert.Contains("evidence?.SpotifyId", resolver, StringComparison.Ordinal);
        Assert.Contains("evidence?.AppleId", resolver, StringComparison.Ordinal);
        Assert.Contains("evidence?.DeezerId", resolver, StringComparison.Ordinal);
        Assert.Contains("file_modified_utc TEXT", schema, StringComparison.Ordinal);
        Assert.Contains("spotify_id TEXT", schema, StringComparison.Ordinal);
        Assert.Contains("apple_id TEXT", schema, StringComparison.Ordinal);
        Assert.Contains("deezer_id TEXT", schema, StringComparison.Ordinal);
    }

    [Fact]
    public void Watchlist_sync_finalization_and_download_dedupe_share_the_resolver()
    {
        var sourceRoot = FindSourceRoot();
        var watchlist = File.ReadAllText(Path.Join(sourceRoot, "DeezSpoTag.Web", "Services", "WatchlistEngine.cs"));
        var finalization = File.ReadAllText(Path.Join(sourceRoot, "DeezSpoTag.Web", "Services", "WatchlistFinalizationService.cs"));
        var sync = File.ReadAllText(Path.Join(sourceRoot, "DeezSpoTag.Web", "Services", "PlaylistSyncService.cs"));
        var dedupe = File.ReadAllText(Path.Join(sourceRoot, "DeezSpoTag.Services", "Download", "DownloadDedupeService.cs"));

        Assert.Contains("_localIdentityResolver.ResolveAsync", watchlist, StringComparison.Ordinal);
        Assert.Contains("_localIdentityResolver.ResolveAsync", finalization, StringComparison.Ordinal);
        Assert.Contains("_localIdentityResolver.ResolveAsync", sync, StringComparison.Ordinal);
        Assert.Contains("_ambiguityResolver.ResolveAsync", dedupe, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Song (Live)", "Song (Live)", null, null, 100)]
    [InlineData("Song (Live)", "Song", null, null, 0)]
    [InlineData("Song (Remix)", "Song (Acoustic)", null, null, 0)]
    [InlineData("Song", "Song", true, false, 0)]
    [InlineData("Song", "Song", true, true, 100)]
    public void Variant_resolution_preserves_recording_variants(
        string requested,
        string candidate,
        bool? requestedExplicit,
        bool? candidateExplicit,
        int expected)
    {
        Assert.Equal(
            expected,
            WatchlistLocalIdentityResolver.ScoreVariant(
                requested,
                candidate,
                requestedExplicit,
                candidateExplicit));
    }

    [Theory]
    [InlineData("Album (Deluxe)", "Album (Deluxe)", 150)]
    [InlineData("Album (Deluxe)", "Album", 0)]
    [InlineData("Album - EP", "Album - EP", 150)]
    [InlineData("Album (Anniversary)", "Album (Remaster)", 0)]
    public void Release_resolution_preserves_editions(string requested, string candidate, int expected)
    {
        Assert.Equal(expected, WatchlistLocalIdentityResolver.ScoreRelease(requested, candidate));
    }

    [Fact]
    public void Cross_platform_identity_extracts_spotify_apple_and_deezer_track_ids()
    {
        var ids = WatchlistLocalIdentityResolver.ExtractPlatformIds(
            "https://open.spotify.com/track/4abcXYZ",
            "https://music.apple.com/us/song/title/123456789?i=123456789",
            "https://www.deezer.com/track/987654321");

        Assert.Equal("4abcXYZ", ids.SpotifyId);
        Assert.Equal("123456789", ids.AppleId);
        Assert.Equal("987654321", ids.DeezerId);
    }

    [Fact]
    public void Shazam_cache_is_invalidated_when_the_file_changes()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "first");
            var file = new FileInfo(path);
            var cache = new ShazamTrackCacheDto(
                1,
                "matched",
                "shazam-1",
                "Title",
                "Artist",
                "ISRC",
                Array.Empty<RecommendationTrackDto>(),
                DateTimeOffset.UtcNow,
                null,
                file.FullName,
                file.Length,
                new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero));
            Assert.True(WatchlistLocalIdentityResolver.CacheMatchesFile(cache, file));

            File.AppendAllText(path, "-changed");
            file.Refresh();
            Assert.False(WatchlistLocalIdentityResolver.CacheMatchesFile(cache, file));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Metadata_tiebreaker_counts_only_tags_enabled_by_the_folder_profile()
    {
        var config = new UnifiedTagConfig();
        foreach (var property in typeof(UnifiedTagConfig).GetProperties())
        {
            if (property.PropertyType == typeof(TagSource))
            {
                property.SetValue(config, TagSource.None);
            }
        }
        config.Title = TagSource.DownloadSource;
        config.AlbumArtist = TagSource.AutoTagPlatform;
        config.Genre = TagSource.Both;

        var score = WatchlistLocalIdentityResolver.ScorePopulatedProfileTags(
            config,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "Title",
                "AlbumArtist",
                "Bpm"
            });

        Assert.Equal(2, score);
    }

    private static string FindSourceRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null)
        {
            if (Directory.Exists(Path.Join(directory.FullName, "DeezSpoTag.Web"))
                && Directory.Exists(Path.Join(directory.FullName, "DeezSpoTag.Services")))
            {
                return directory.FullName;
            }
            directory = directory.Parent;
        }
        throw new DirectoryNotFoundException("DeezSpoTag source root was not found.");
    }
}
