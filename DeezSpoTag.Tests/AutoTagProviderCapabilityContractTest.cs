using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Tasks;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Services.Audiomack;
using DeezSpoTag.Web.Services.AutoTag;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class AutoTagProviderCapabilityContractTest
{
    private static readonly SupportedTag[] UnsupportedSpotifyAudioTags =
    [
        SupportedTag.BPM,
        SupportedTag.Key,
        SupportedTag.Danceability,
        SupportedTag.Energy,
        SupportedTag.Valence,
        SupportedTag.Acousticness,
        SupportedTag.Instrumentalness,
        SupportedTag.Speechiness,
        SupportedTag.Loudness,
        SupportedTag.Tempo,
        SupportedTag.TimeSignature,
        SupportedTag.Liveness
    ];

    [Fact]
    public void CreditProvidersAdvertiseTheirSeparateCreditCapabilities()
    {
        var env = new StubWebHostEnvironment();
        Assert.Contains(SupportedTag.Songwriter, new DiscogsPlatform(env).Describe().SupportedTags);
        Assert.Contains(SupportedTag.RecordingEngineer, new DiscogsPlatform(env).Describe().SupportedTags);
        Assert.Contains(SupportedTag.Songwriter, new MusicBrainzPlatform(env).Describe().SupportedTags);
        Assert.Contains(SupportedTag.Producer, new DeezerPlatform(env).Describe().SupportedTags);
        Assert.DoesNotContain(SupportedTag.Producer, new SpotifyPlatform(env).Describe().SupportedTags);
    }

    [Fact]
    public void WordSynchronizedLyricsProviders_AdvertiseTtmlOutput()
    {
        var environment = new StubWebHostEnvironment();
        var descriptors = new IAutoTagPlatform[]
        {
            new MusixmatchPlatform(environment),
            new YouLyPlusPlatform(environment),
            new BetterLyricsPlatform(environment)
        };

        foreach (var provider in descriptors)
        {
            Assert.Contains(SupportedTag.TtmlLyrics, provider.Describe().SupportedTags);
        }
    }

    [Fact]
    public void Spotify_DoesNotAdvertiseUnavailableAudioFeatures()
    {
        var descriptor = new SpotifyPlatform(new StubWebHostEnvironment()).Describe();

        foreach (var tag in UnsupportedSpotifyAudioTags)
        {
            Assert.DoesNotContain(tag, descriptor.SupportedTags);
        }

        foreach (var tag in new[]
                 {
                     "bpm", "key", "danceability", "energy", "valence", "acousticness",
                     "instrumentalness", "speechiness", "loudness", "tempo", "timeSignature",
                     "liveness"
                 })
        {
            Assert.DoesNotContain(tag, descriptor.DownloadTags, StringComparer.OrdinalIgnoreCase);
        }

        Assert.Contains(SupportedTag.Source, descriptor.SupportedTags);
        Assert.Contains("source", descriptor.DownloadTags, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void SpotifyAutoTag_DoesNotRequestOrPropagateUnavailableAudioFeatures()
    {
        var clientSource = File.ReadAllText(Path.Combine(
            ResolveRepoRoot(),
            "DeezSpoTag.Web",
            "Services",
            "AutoTag",
            "SpotifyClient.cs"));
        var metadataSource = File.ReadAllText(Path.Combine(
            ResolveRepoRoot(),
            "DeezSpoTag.Web",
            "Services",
            "SpotifyMetadataService.cs"));
        var pathfinderSource = File.ReadAllText(Path.Combine(
            ResolveRepoRoot(),
            "DeezSpoTag.Web",
            "Services",
            "SpotifyPathfinderMetadataClient.cs"));
        Assert.DoesNotContain("HydrateTrackAudioFeaturesAsync", clientSource, StringComparison.Ordinal);
        Assert.DoesNotContain("HydrateTrackAudioFeaturesAsync", metadataSource, StringComparison.Ordinal);
        Assert.DoesNotContain("FetchTrackAudioFeaturesByIdsAsync", pathfinderSource, StringComparison.Ordinal);

        var input = new SpotifyTrackInfo
        {
            TrackId = "0VjIjW4GlUZAMYd2vXMi3b",
            Danceability = 0.75,
            Energy = 0.8,
            Tempo = 120,
            Key = "C"
        };
        var mapped = (AutoTagTrack)typeof(SpotifyMatcher)
            .GetMethod("ToAutoTagTrack", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [input])!;

        Assert.Null(mapped.Danceability);
        Assert.Null(mapped.Energy);
        Assert.Null(mapped.Tempo);
        Assert.Null(mapped.Bpm);
        Assert.Null(mapped.Key);
    }

    [Fact]
    public void AutoTag_UsesStoredSpotifyAuthBeforeBackgroundLiveValidation()
    {
        var script = File.ReadAllText(Path.Combine(
            ResolveRepoRoot(),
            "DeezSpoTag.Web",
            "wwwroot",
            "js",
            "autotag.js"));

        Assert.Contains("function applyStoredPlatformAuthReadiness()", script, StringComparison.Ordinal);
        Assert.Contains("state.platformAuth?.spotifyConnected === true", script, StringComparison.Ordinal);
        Assert.Contains("connected: hasSpotifyAuthFromPlatformState()", script, StringComparison.Ordinal);
        Assert.Contains("state.authReady = true;", script, StringComparison.Ordinal);

        var storedAuthIndex = script.IndexOf("const authData = await loadStoredAuth();", StringComparison.Ordinal);
        var readinessIndex = script.IndexOf("applyStoredPlatformAuthReadiness();", storedAuthIndex, StringComparison.Ordinal);
        var liveValidationIndex = script.IndexOf("const spotifyStatusRefresh = loadSpotifyStatus()", storedAuthIndex, StringComparison.Ordinal);
        var initialRenderIndex = script.IndexOf("loadConfigToUI();", storedAuthIndex, StringComparison.Ordinal);

        Assert.True(storedAuthIndex >= 0);
        Assert.True(readinessIndex > storedAuthIndex);
        Assert.True(liveValidationIndex > readinessIndex);
        Assert.True(initialRenderIndex > liveValidationIndex);
    }

    [Fact]
    public void AutoTagTrack_RawTagLookupIsCaseInsensitive()
    {
        var track = new AutoTagTrack();

        track.Other["SOURCE"] = ["SPOTIFY"];

        Assert.Equal("SPOTIFY", Assert.Single(track.Other["source"]));
    }

    [Fact]
    public void CapabilityPlanner_MapsEveryProviderSpecificWritableTag()
    {
        var field = typeof(LocalAutoTagRunner).GetField(
            "SupportedTagMap",
            BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("SupportedTagMap not found.");
        var map = Assert.IsAssignableFrom<IDictionary>(field.GetValue(null));

        Assert.Equal(SupportedTag.ReplayGain, map["replayGain"]);
        Assert.Equal(SupportedTag.Source, map["source"]);
        Assert.Equal(SupportedTag.Rating, map["rating"]);
        Assert.Equal(SupportedTag.Language, map["language"]);
        Assert.Equal(SupportedTag.Lyricist, map["lyricist"]);
        Assert.Equal(SupportedTag.Publisher, map["publisher"]);
        Assert.Equal(SupportedTag.Description, map["description"]);
    }

    [Fact]
    public void AudioFilePersistenceVerifier_HandlesEveryAudioFileTagForEachSupportedFormat()
    {
        var source = ReadLocalAutoTagRunnerSource();
        var audioFileTags = Enum.GetValues<SupportedTag>()
            .Where(tag => tag is not SupportedTag.TtmlLyrics and not SupportedTag.OtherTags)
            .ToList();

        AssertSwitchHandlesEveryTag(source, "HasId3Tag", audioFileTags);
        AssertSwitchHandlesEveryTag(source, "HasVorbisTag", audioFileTags);
        AssertSwitchHandlesEveryTag(source, "HasMp4Tag", audioFileTags);
    }

    [Fact]
    public void WriterVerification_UsesActualOverwriteAwareWriteContract()
    {
        var source = ReadLocalAutoTagRunnerSource();

        Assert.Contains("var writeResult = await TagFileAsync(", source, StringComparison.Ordinal);
        Assert.Contains("returnedTags.IntersectWith(writeResult.AttemptedTags);", source, StringComparison.Ordinal);
        Assert.Contains("HashSet<SupportedTag> AttemptedTags", source, StringComparison.Ordinal);
        Assert.Contains("context.AttemptedTags.Add(tag);", source, StringComparison.Ordinal);
        Assert.Contains("ShouldOverwriteTag(context.Config, tag)", source, StringComparison.Ordinal);
        Assert.Contains("ShouldOverwriteRawTag(context.File, context.Extension, context.Config, configTagKey, rawName)", source, StringComparison.Ordinal);
        Assert.Contains("MarkAttemptedIfPresent(context, file, SupportedTag.ReleaseDate);", source, StringComparison.Ordinal);
        Assert.Contains("MarkAttemptedIfPresent(context, file, SupportedTag.TrackNumber);", source, StringComparison.Ordinal);
        Assert.Contains("MarkAttemptedIfPresent(context, file, SupportedTag.AlbumArt);", source, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryRegisteredPlatformHasAnExplicitWritableCapabilityContract()
    {
        var descriptors = CreateAllPlatforms().Select(platform => platform.Describe()).ToList();
        var map = GetSupportedTagMap();
        var writable = map.Values.Cast<SupportedTag>().ToHashSet();

        Assert.Equal(18, descriptors.Count);
        Assert.Equal(18, descriptors.Select(descriptor => descriptor.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(descriptors, descriptor =>
        {
            Assert.NotEmpty(descriptor.SupportedTags);
            Assert.Equal(descriptor.SupportedTags, descriptor.Platform.SupportedTags);
            Assert.Equal(descriptor.DownloadTags, descriptor.Platform.DownloadTags);
            Assert.All(descriptor.SupportedTags, tag => Assert.Contains(tag, writable));
            Assert.All(descriptor.DownloadTags, tag => Assert.True(map.Contains(tag), $"{descriptor.Id} offers unwritable download tag '{tag}'."));
        });
    }

    [Fact]
    public void EnhancementTagSelection_ExposesEveryRegisteredPlatformCapability()
    {
        var script = File.ReadAllText(Path.Combine(
            ResolveRepoRoot(),
            "DeezSpoTag.Web",
            "wwwroot",
            "js",
            "autotag.js"));
        var tagList = ExtractConstArray(script, "const TAGS = [");
        var exposed = tagList
            .Split(["tag:"], StringSplitOptions.None)
            .Select(part =>
            {
                var start = part.IndexOf('"');
                if (start < 0)
                {
                    return null;
                }

                var end = part.IndexOf('"', start + 1);
                return end > start ? part[(start + 1)..end] : null;
            })
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var descriptor in CreateAllPlatforms().Select(platform => platform.Describe()))
        {
            foreach (var tag in descriptor.SupportedTags)
            {
                Assert.Contains(ToUiTagKey(tag), exposed);
            }
        }
    }

    [Fact]
    public void MultiArtistSelection_UsesTheArtistProviderCapability()
    {
        var script = File.ReadAllText(Path.Combine(
            ResolveRepoRoot(),
            "DeezSpoTag.Web",
            "wwwroot",
            "js",
            "autotag.js"));

        Assert.Contains("if (normalized === \"artists\")", script, StringComparison.Ordinal);
        Assert.Contains("return \"artist\";", script, StringComparison.Ordinal);
    }

    [Fact]
    public void EnrichmentAndEnhancementCatalog_ExposesEveryConcreteProviderMetadataTag()
    {
        var script = File.ReadAllText(Path.Combine(
            ResolveRepoRoot(),
            "DeezSpoTag.Web",
            "wwwroot",
            "js",
            "autotag.js"));
        var tagList = ExtractConstArray(script, "const TAGS = [");
        var exposed = tagList
            .Split(["tag:"], StringSplitOptions.None)
            .Select(part =>
            {
                var start = part.IndexOf('"');
                if (start < 0)
                {
                    return null;
                }

                var end = part.IndexOf('"', start + 1);
                return end > start ? part[(start + 1)..end] : null;
            })
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var normalize = typeof(AutoTagService).GetMethod(
            "NormalizeSupportedTagKey",
            BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("AutoTagService.NormalizeSupportedTagKey not found.");

        foreach (var descriptor in CreateAllPlatforms().Select(platform => platform.Describe()))
        {
            foreach (var providerTag in descriptor.DownloadTags.Where(tag => !IsLyricsTagKey(tag)))
            {
                var canonicalTag = Assert.IsType<string>(normalize.Invoke(null, [providerTag]));
                Assert.Contains(canonicalTag, exposed);
            }
        }
    }

    [Fact]
    public void DownloadTagContracts_DoNotOmitNonLyricsProviderCapabilities()
    {
        var normalize = typeof(AutoTagService).GetMethod(
            "NormalizeSupportedTagKey",
            BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("AutoTagService.NormalizeSupportedTagKey not found.");

        foreach (var descriptor in CreateAllPlatforms().Select(platform => platform.Describe()).Where(descriptor => descriptor.DownloadTags.Count > 0))
        {
            var normalizedDownloadTags = descriptor.DownloadTags
                .Select(tag => Assert.IsType<string>(normalize.Invoke(null, [tag])))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var supportedTag in descriptor.SupportedTags.Where(tag => !IsLyricsTag(tag)))
            {
                Assert.Contains(ToUiTagKey(supportedTag), normalizedDownloadTags);
            }
        }
    }

    [Fact]
    public async System.Threading.Tasks.Task MetadataRendering_UsesOnlyExplicitContracts_NotHistoricalObservedTags()
    {
        var environment = new StubWebHostEnvironment();
        var registry = new PortedPlatformRegistry(
        [
            new ShazamPlatform(environment),
            new SpotifyPlatform(environment)
        ]);
        var service = new AutoTagMetadataService(registry, NullLogger<AutoTagMetadataService>.Instance);

        var json = await service.GetPlatformsJsonAsync();
        using var document = JsonDocument.Parse(Assert.IsType<string>(json));
        var shazam = document.RootElement.EnumerateArray().Single(item => item.GetProperty("id").GetString() == "shazam");
        var spotify = document.RootElement.EnumerateArray().Single(item => item.GetProperty("id").GetString() == "spotify");
        var shazamTags = shazam.GetProperty("supportedTags").EnumerateArray().Select(item => item.GetString()).ToList();
        var spotifyTags = spotify.GetProperty("supportedTags").EnumerateArray().Select(item => item.GetString()).ToList();

        Assert.DoesNotContain("releaseId", shazamTags);
        Assert.DoesNotContain("catalogNumber", shazamTags);
        Assert.DoesNotContain("bpm", spotifyTags);
        Assert.DoesNotContain("danceability", spotifyTags);
    }

    [Fact]
    public void ProviderDescriptors_IncludeOnlyProviderOwnedMappedMetadata()
    {
        var environment = new StubWebHostEnvironment();

        AssertContainsAll(
            new DeezerPlatform(environment).Describe(),
            SupportedTag.Version,
            SupportedTag.ReplayGain,
            SupportedTag.Copyright,
            SupportedTag.Source,
            SupportedTag.Composer,
            SupportedTag.InvolvedPeople);
        AssertContainsAll(
            new BoomplayPlatform(environment).Describe(),
            SupportedTag.ReleaseId,
            SupportedTag.AlbumId,
            SupportedTag.Composer,
            SupportedTag.Language,
            SupportedTag.Source);
        AssertContainsAll(
            new ItunesPlatform(environment).Describe(),
            SupportedTag.Source);
        AssertContainsAll(
            new BandcampPlatform(environment).Describe(),
            SupportedTag.AlbumArtist,
            SupportedTag.RecordingId,
            SupportedTag.ArtistId,
            SupportedTag.AlbumArtistId,
            SupportedTag.AlbumId,
            SupportedTag.Description);
        AssertContainsAll(
            new ShazamPlatform(environment).Describe(),
            SupportedTag.Composer,
            SupportedTag.Lyricist,
            SupportedTag.Publisher,
            SupportedTag.Language,
            SupportedTag.ArtistId);
        AssertContainsAll(
            new SpotifyPlatform(environment).Describe(),
            SupportedTag.Copyright,
            SupportedTag.ArtistId,
            SupportedTag.AlbumArtistId);
        AssertContainsAll(
            new DiscogsPlatform(environment).Describe(),
            SupportedTag.ReleaseCountry,
            SupportedTag.Media,
            SupportedTag.Composer,
            SupportedTag.Lyricist,
            SupportedTag.Publisher,
            SupportedTag.Remixer,
            SupportedTag.InvolvedPeople);
        AssertContainsAll(
            new BeatportPlatform(environment).Describe(),
            SupportedTag.RecordingId,
            SupportedTag.ArtistId,
            SupportedTag.AlbumArtistId,
            SupportedTag.AlbumId,
            SupportedTag.Barcode);
        AssertContainsAll(
            new TraxsourcePlatform(environment).Describe(),
            SupportedTag.RecordingId,
            SupportedTag.ArtistId,
            SupportedTag.AlbumArtistId,
            SupportedTag.AlbumId);

        Assert.DoesNotContain(SupportedTag.CatalogNumber, new DeezerPlatform(environment).Describe().SupportedTags);
        Assert.DoesNotContain(SupportedTag.Rating, new DeezerPlatform(environment).Describe().SupportedTags);
        Assert.DoesNotContain(SupportedTag.CatalogNumber, new BpmSupremePlatform(environment).Describe().SupportedTags);
        Assert.DoesNotContain(SupportedTag.ReleaseId, new ShazamPlatform(environment).Describe().SupportedTags);
        Assert.Contains(SupportedTag.AlbumArtistId, new ItunesPlatform(environment).Describe().SupportedTags);
        Assert.Contains(SupportedTag.ReleaseCountry, new ItunesPlatform(environment).Describe().SupportedTags);
    }

    [Fact]
    public void ProviderMappers_PreserveOwnedIdentifiersAndDoNotFabricateCatalogNumbers()
    {
        var deezer = new DeezerTrack
        {
            Id = 3135556,
            Title = "Harder Better Faster Stronger",
            TitleShort = "Harder Better Faster Stronger",
            Artist = new DeezerArtist { Id = 27, Name = "Daft Punk" },
            Album = new DeezerAlbum { Id = 302127, Title = "Discovery" }
        }.ToTrackInfo();
        Assert.Equal("3135556", deezer.TrackId);
        Assert.Null(typeof(DeezerTrackInfo).GetProperty("CatalogNumber"));

        var bpm = Assert.Single(new BpmSupremeSong
        {
            Id = 41234,
            Title = "Club Edit",
            Artist = "Test Artist",
            Genre = new BpmSupremeGenre { Name = "House" }
        }.ToTracks());
        Assert.Equal("41234", bpm.TrackId);
        Assert.Null(typeof(BpmSupremeTrackInfo).GetProperty("CatalogNumber"));

        var boomplay = InvokeMapper<BoomplayMatcher, BoomplayTrackMetadata>(
            new BoomplayTrackMetadata
            {
                Id = "12345678",
                AlbumId = "87654321",
                Title = "Owned Identity",
                Artist = "Artist"
            });
        Assert.Equal("12345678", boomplay.TrackId);
        Assert.Equal("87654321", boomplay.ReleaseId);
        Assert.Equal("87654321", boomplay.AlbumId);

        var boomplayPublisher = InvokeMapper<BoomplayMatcher, BoomplayTrackMetadata>(
            new BoomplayTrackMetadata
            {
                Id = "publisher-track",
                Title = "Publisher Track",
                Artist = "Publisher Artist",
                Publisher = "Publisher Name"
            });
        Assert.Equal("Publisher Name", boomplayPublisher.Publisher);
        AssertReturnedTagsAreOffered(
            new BoomplayPlatform(new StubWebHostEnvironment()).Describe(),
            boomplayPublisher);
    }

    [Fact]
    public void ProviderMappers_ReturnEveryNewlyOfferedValue()
    {
        var itunes = InvokeMapper<ItunesMatcher, ItunesTrackInfo>(new ItunesTrackInfo
        {
            TrackId = "1710609788",
            ReleaseId = "1710609780",
            ArtistId = "1234",
            AlbumArtistId = "5678",
            ReleaseCountry = "US",
            Title = "Apple Track",
            Artists = ["Apple Artist"],
            AlbumArtists = ["Apple Album Artist"],
            Album = "Apple Album",
            Url = "https://music.apple.com/us/song/apple-track/1710609788",
            Duration = TimeSpan.FromMinutes(3),
            Genres = ["Pop"],
            ReleaseDate = new DateTime(2026, 3, 1),
            TrackNumber = 2,
            TrackTotal = 12,
            DiscNumber = 1,
            DiscTotal = 2,
            ReleaseType = "album",
            Isrc = "USAAA2600002",
            Label = "Apple Label",
            Copyright = "℗ 2026 Apple Label",
            Explicit = true,
            Art = "https://example.test/apple.jpg"
        });
        Assert.Equal("iTunes", Assert.Single(itunes.Other["source"]));
        Assert.Equal("1710609788", Assert.Single(itunes.Other["sourceId"]));
        Assert.Equal("5678", itunes.AlbumArtistId);
        Assert.Equal("US", itunes.ReleaseCountry);
        AssertReturnedTagsAreOffered(new ItunesPlatform(new StubWebHostEnvironment()).Describe(), itunes);

        var bandcamp = InvokeMapper<BandcampMatcher, BandcampTrackInfo>(new BandcampTrackInfo
        {
            Title = "Bandcamp Track",
            TrackId = "bandcamp-track",
            ReleaseId = "bandcamp-album",
            ArtistId = "bandcamp-artist",
            AlbumArtistId = "bandcamp-album-artist",
            TrackTotal = 8,
            Duration = TimeSpan.FromMinutes(4),
            Description = "Bandcamp description"
        });
        Assert.Equal("album", bandcamp.ReleaseType, ignoreCase: true);
        Assert.Equal(TimeSpan.FromMinutes(4), bandcamp.Duration);
        Assert.Equal("bandcamp-track", bandcamp.RecordingId);
        Assert.Equal("bandcamp-artist", bandcamp.ArtistId);
        Assert.Equal("bandcamp-album-artist", bandcamp.AlbumArtistId);
        Assert.Equal("bandcamp-album", bandcamp.AlbumId);
        Assert.Equal("Bandcamp description", bandcamp.Description);
        AssertReturnedTagsAreOffered(new BandcampPlatform(new StubWebHostEnvironment()).Describe(), bandcamp);

        var audiomack = InvokeMapper<AudiomackMatcher, AudiomackSongCandidate>(new AudiomackSongCandidate(
            Id: "78139729", Title: "Audiomack Track", Artist: "Audiomack Artist", Album: "Audiomack Album",
            Genre: "afrobeats", Mood: "party", Isrc: "ZA40S2401187", Label: "Audiomack Label",
            DurationSeconds: 180, ArtworkUrl: "https://example.test/audiomack.jpg",
            ReleasedDate: "2024-01-01T00:00:00Z", Url: "https://audiomack.com/artist/song/track",
            UrlSlug: "track", ArtistSlug: "artist", UploaderName: "Audiomack Artist", AlbumId: "55501")
        {
            UploaderId = "16579133",
            Subgenres = new[] { "amapiano" },
            Upc = "085365330924",
            Explicit = "no"
        });
        Assert.Equal("16579133", audiomack.ArtistId);
        Assert.Equal("ZA40S2401187", audiomack.Isrc);
        Assert.Equal("55501", audiomack.AlbumId);
        Assert.Equal("085365330924", audiomack.Barcode);
        Assert.False(audiomack.Explicit);
        Assert.Null(audiomack.ReleaseId);
        // The net that catches a fetched-but-unclaimed tag (isrc was one).
        AssertReturnedTagsAreOffered(new AudiomackPlatform(new StubWebHostEnvironment()).Describe(), audiomack);

        var discogs = InvokeMapper<DiscogsMatcher, DiscogsTrackInfo>(new DiscogsTrackInfo
        {
            Title = "Discogs Track",
            TrackTotal = 9,
            ReleaseCountry = "US",
            ArtistId = "discogs-artist",
            AlbumArtistId = "discogs-album-artist",
            AlbumId = "discogs-release",
            Media = ["1 x Vinyl, LP"],
            Composers = ["Discogs Composer"],
            Remixers = ["Discogs Remixer"],
            InvolvedPeople = ["Producer: Discogs Producer"],
            Lyricist = "Discogs Lyricist",
            Publisher = "Discogs Publisher"
        });
        Assert.Equal("album", discogs.ReleaseType, ignoreCase: true);
        Assert.Equal("US", discogs.ReleaseCountry);
        Assert.Equal("discogs-artist", discogs.ArtistId);
        Assert.Equal("discogs-album-artist", discogs.AlbumArtistId);
        Assert.Equal("discogs-release", discogs.AlbumId);
        Assert.Equal("1 x Vinyl, LP", Assert.Single(discogs.Media));
        Assert.Equal("Discogs Lyricist", discogs.Lyricist);
        Assert.Equal("Discogs Publisher", discogs.Publisher);
        AssertReturnedTagsAreOffered(new DiscogsPlatform(new StubWebHostEnvironment()).Describe(), discogs);

        var spotify = InvokeMapper<SpotifyMatcher, SpotifyTrackInfo>(new SpotifyTrackInfo
        {
            Title = "Spotify Track",
            Artists = ["Spotify Artist"],
            TrackId = "0VjIjW4GlUZAMYd2vXMi3b",
            ReleaseId = "album-id",
            ArtistId = "spotify-artist-id",
            AlbumArtistId = "spotify-album-artist-id",
            Duration = TimeSpan.FromMinutes(3),
            Copyright = "℗ 2026 Spotify Label"
        });
        Assert.Equal("℗ 2026 Spotify Label", Assert.Single(spotify.Other["copyright"]));
        Assert.Equal("spotify-artist-id", spotify.ArtistId);
        Assert.Equal("spotify-album-artist-id", spotify.AlbumArtistId);
        AssertReturnedTagsAreOffered(new SpotifyPlatform(new StubWebHostEnvironment()).Describe(), spotify);

        var beatport = AutoTagTrackFactory.FromBeatport(new BeatportTrackInfo
        {
            Title = "Beatport Track",
            Version = "Extended Mix",
            Artists = ["Artist"],
            AlbumArtists = ["Album Artist"],
            Album = "Release",
            Key = "8A",
            Bpm = 124,
            Genres = ["House"],
            Styles = ["Deep House"],
            Art = "https://example.test/beatport.jpg",
            Url = "https://beatport.com/track/test/100",
            Label = "Label",
            CatalogNumber = "CAT100",
            Barcode = "123456789012",
            TrackId = "100",
            ReleaseId = "200",
            ArtistId = "300",
            AlbumArtistId = "400",
            AlbumId = "200",
            Duration = TimeSpan.FromMinutes(6),
            Remixers = ["Remixer"],
            TrackNumber = 2,
            TrackTotal = 10,
            Isrc = "USAAA2600001",
            ReleaseDate = new DateTime(2026, 1, 1),
            PublishDate = new DateTime(2025, 12, 1),
            Other = [("BEATPORT_EXCLUSIVE", ["1"])]
        });
        Assert.Equal("123456789012", beatport.Barcode);
        Assert.Equal("100", beatport.RecordingId);
        Assert.Equal("300", beatport.ArtistId);
        Assert.Equal("400", beatport.AlbumArtistId);
        Assert.Equal("200", beatport.AlbumId);
        AssertReturnedTagsAreOffered(new BeatportPlatform(new StubWebHostEnvironment()).Describe(), beatport);

        var traxsource = AutoTagTrackFactory.FromTraxsource(new TraxsourceTrackInfo
        {
            Title = "Traxsource Track",
            Version = "Original Mix",
            Artists = ["Artist"],
            AlbumArtists = ["Album Artist"],
            Album = "Release",
            Key = "Am",
            Bpm = 122,
            Genres = ["Soulful House"],
            Art = "https://example.test/traxsource.jpg",
            Url = "https://traxsource.com/track/300/test",
            Label = "Label",
            CatalogNumber = "CAT300",
            TrackId = "300",
            ReleaseId = "400",
            ArtistId = "500",
            AlbumArtistId = "600",
            AlbumId = "400",
            Duration = TimeSpan.FromMinutes(5),
            TrackNumber = 1,
            TrackTotal = 8,
            ReleaseDate = new DateTime(2026, 2, 1)
        });
        Assert.Equal("300", traxsource.RecordingId);
        Assert.Equal("500", traxsource.ArtistId);
        Assert.Equal("600", traxsource.AlbumArtistId);
        Assert.Equal("400", traxsource.AlbumId);
        AssertReturnedTagsAreOffered(new TraxsourcePlatform(new StubWebHostEnvironment()).Describe(), traxsource);
    }

    [Fact]
    public void ProviderSourceModels_PreserveAllOwnedMetadataExposedAsTags()
    {
        var bandcamp = new BandcampTrack
        {
            Name = "Timed Track",
            Duration = "PT3M42S",
            InAlbum = new BandcampAlbumSmall
            {
                Name = "Timed Album",
                Id = "album-id",
                NumTracks = 8,
                ByArtist = new BandcampArtistSmall { Name = "Bandcamp Artist" }
            },
            ByArtist = new BandcampArtistSmall
            {
                Name = "Bandcamp Artist",
                Id = "https://bandcamp.test/artist/bandcamp-artist"
            },
            Publisher = new BandcampPublisherSmall { Name = "Bandcamp Label" }
        }.ToTrackInfo();
        Assert.Equal(TimeSpan.FromMinutes(3) + TimeSpan.FromSeconds(42), bandcamp.Duration);
        Assert.Equal("https://bandcamp.test/artist/bandcamp-artist", bandcamp.ArtistId);

        var itunes = new ItunesSearchResult
        {
            WrapperType = "track",
            TrackName = "Apple Track",
            ArtistName = "Track Artist",
            ArtistId = 10,
            CollectionArtistName = "Album Artist",
            CollectionArtistId = 20,
            CollectionName = "Apple Album",
            TrackId = 30,
            CollectionId = 40,
            Country = "US"
        }.ToTrackInfo(new ItunesMatchConfig());
        Assert.NotNull(itunes);
        Assert.Equal("10", itunes!.ArtistId);
        Assert.Equal("20", itunes.AlbumArtistId);
        Assert.Equal("US", itunes.ReleaseCountry);

        var spotifySummary = new SpotifyTrackSummary(
            "spotify-track",
            "Spotify Track",
            "Track Artist, Album Artist",
            "Spotify Album",
            180000,
            "https://open.spotify.com/track/spotify-track",
            null,
            null)
        {
            AlbumArtist = "Album Artist",
            ArtistIds = ["track-artist-id", "album-artist-id"]
        };
        var spotifyMapper = typeof(SpotifyClient).GetMethod(
            "ToTrackInfo",
            BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("SpotifyClient.ToTrackInfo not found.");
        var spotify = Assert.IsType<SpotifyTrackInfo>(spotifyMapper.Invoke(null, [spotifySummary]));
        Assert.Equal("track-artist-id", spotify.ArtistId);
        Assert.Equal("album-artist-id", spotify.AlbumArtistId);
    }

    [Fact]
    public void MultiArtistSelection_HasAnIndependentRawTagWriterAndPersistenceCheck()
    {
        var source = ReadLocalAutoTagRunnerSource();
        var writer = ExtractVoidMethodBody(source, "WriteArtistsTag");
        var verification = ExtractAnyMethodBody(source, "VerifyPersistedTags");

        Assert.Contains("context.EnabledTags.Contains(ArtistsTag)", writer, StringComparison.Ordinal);
        Assert.Contains("context.EffectiveTagSettings.Artists", writer, StringComparison.Ordinal);
        Assert.Contains("\"ARTISTS\"", writer, StringComparison.Ordinal);
        Assert.Contains("SetRawIfAllowed", writer, StringComparison.Ordinal);
        Assert.Contains("HasRawTag(file, extension, \"ARTISTS\")", verification, StringComparison.Ordinal);
    }

    [Fact]
    public void MusicBrainzAlbumIdentity_IsOwnedByTheProviderIdentityContract()
    {
        var identity = PartialSourceReader.ReadTypeSource("DeezSpoTag.Web", "Services", "AutoTag", "AutoTagIdentityTags.cs");
        Assert.Contains("\"MUSICBRAINZ_ALBUMID\"", identity, StringComparison.Ordinal);
        Assert.Contains("\"MUSICBRAINZ_ALBUMARTISTID\"", identity, StringComparison.Ordinal);
        Assert.Contains("\"MUSICBRAINZ_RELEASE_ID\"", identity, StringComparison.Ordinal);
        Assert.DoesNotContain("\"ALBUMID\"", identity, StringComparison.Ordinal);

        var source = ReadLocalAutoTagRunnerSource();
        var writerStart = source.IndexOf(
            "private static Task<ProviderIdentityWriteResult> WriteProviderIdentityAsync(",
            StringComparison.Ordinal);
        Assert.True(writerStart >= 0, "the single provider identity writer was not found");
        var writer = source[writerStart..source.IndexOf(
            "private sealed class ProviderIdentityTagSession",
            writerStart,
            StringComparison.Ordinal)];
        var verification = ExtractAnyMethodBody(source, "VerifyPersistedTags");

        Assert.Contains("AutoTagIdentityTags.ResolveFamily", writer, StringComparison.Ordinal);
        Assert.Contains("VerifyProviderIdentityFieldPersisted", verification, StringComparison.Ordinal);
        Assert.DoesNotContain("WriteSourceIdentityTags", source, StringComparison.Ordinal);
    }

    [Fact]
    public void PlatformLyricsResolution_IsRestrictedToTheCurrentProvider()
    {
        var source = PartialSourceReader.ReadTypeSource("DeezSpoTag.Web", "Services", "AutoTag", "LocalAutoTagRunner.cs");
        var populateStart = source.IndexOf("private async Task PopulatePlatformLyricsAsync(", StringComparison.Ordinal);
        var lyricsPassStart = source.IndexOf("private async Task<AutoTagMatchResult?> MatchLyricsProviderAsync(", StringComparison.Ordinal);
        Assert.True(populateStart >= 0, "PopulatePlatformLyricsAsync was not found.");
        Assert.True(lyricsPassStart >= 0, "MatchLyricsProviderAsync was not found.");
        var populate = source[populateStart..lyricsPassStart];
        var lyricsPass = source[lyricsPassStart..];

        Assert.Contains("lookupSettings.LyricsFallbackOrder = provider;", populate, StringComparison.Ordinal);
        Assert.DoesNotContain("lookupSettings.LyricsFallbackOrder = provider;", lyricsPass, StringComparison.Ordinal);
        Assert.DoesNotContain("lookupSettings.LyricsFallbackEnabled = true;", lyricsPass, StringComparison.Ordinal);
        Assert.Contains("LyricsFallbackOrder = string.IsNullOrWhiteSpace(baseSettings.LyricsFallbackOrder)", source, StringComparison.Ordinal);
        Assert.Contains("LrcTimingPreference = LrcTimingModes.Normalize(", source, StringComparison.Ordinal);
        Assert.Contains("RestrictLyricsRequestToProvider", source, StringComparison.Ordinal);
        Assert.Contains("LyricsProviderRegistry.IsRegistered(provider)", source, StringComparison.Ordinal);
        Assert.Contains("LyricsProviderRegistry.YouLyPlus", source, StringComparison.Ordinal);
        Assert.Contains("LyricsProviderRegistry.BetterLyrics", source, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ServiceEffectiveCapability_UsesDescriptorWritesWithoutDownloadOnlyTags()
    {
        var environment = new StubWebHostEnvironment();
        var writable = new CapabilityDescriptorPlatform(
            "writable-provider",
            [SupportedTag.Title, SupportedTag.Artist, SupportedTag.AlbumArt,
                SupportedTag.SyncedLyrics, SupportedTag.UnsyncedLyrics, SupportedTag.TtmlLyrics],
            ["title", "artist", "cover", "syncedLyrics", "unsyncedLyrics", "ttmlLyrics", "syllableLyrics", "mysteryTag"],
            requiresAuth: false);
        var downloadOnly = new CapabilityDescriptorPlatform(
            "download-only-provider",
            [SupportedTag.Title],
            ["title", "cover", "ttmlLyrics", "syllableLyrics", "mysteryTag"],
            requiresAuth: true);
        var caps = await LoadPlatformCapabilitiesAsync(
            CreateAutoTagService(writable, downloadOnly, new MusixmatchPlatform(environment)));

        var writableTags = CapabilityTags(caps["writable-provider"]!);
        foreach (var expected in new[] { "title", "artist", "albumArt", "syncedLyrics", "unsyncedLyrics", "ttmlLyrics" })
        {
            Assert.Contains(expected, writableTags);
        }
        Assert.DoesNotContain("syllableLyrics", writableTags);
        Assert.DoesNotContain("mysteryTag", writableTags);
        Assert.False(CapabilityRequiresAuth(caps["writable-provider"]!));

        // Everything this provider offers as an AutoTag write is its descriptor write list;
        // cover/synced/unsynced/ttml are download aliases of those same writes, not extra writes.
        Assert.Equal(
            new[] { "albumArt", "artist", "syncedLyrics", "title", "ttmlLyrics", "unsyncedLyrics" },
            writableTags.OrderBy(tag => tag, StringComparer.Ordinal).ToArray());

        var downloadTags = CapabilityTags(caps["download-only-provider"]!);
        Assert.Equal(new[] { "title" }, downloadTags);
        Assert.DoesNotContain("albumArt", downloadTags);
        Assert.DoesNotContain("ttmlLyrics", downloadTags);
        Assert.DoesNotContain("syllableLyrics", downloadTags);
        Assert.DoesNotContain("mysteryTag", downloadTags);
        Assert.True(CapabilityRequiresAuth(caps["download-only-provider"]!));

        // A lyrics/TTML provider still advertises every write it can execute.
        var lyricsTags = CapabilityTags(caps["musixmatch"]!);
        Assert.Contains("syncedLyrics", lyricsTags);
        Assert.Contains("unsyncedLyrics", lyricsTags);
        Assert.Contains("ttmlLyrics", lyricsTags);
        Assert.False(caps.Contains("boomplay"));
    }

    [Fact]
    public void RunnerEligibleWrites_ExcludeDownloadOnlyUnknownAndUnselectedTags()
    {
        var environment = new StubWebHostEnvironment();
        var writable = new CapabilityDescriptorPlatform(
            "writable-provider",
            [SupportedTag.Title, SupportedTag.Artist, SupportedTag.AlbumArt,
                SupportedTag.SyncedLyrics, SupportedTag.UnsyncedLyrics, SupportedTag.TtmlLyrics],
            ["title", "artist", "cover", "syncedLyrics", "unsyncedLyrics", "ttmlLyrics", "syllableLyrics", "mysteryTag"],
            requiresAuth: false);
        var downloadOnly = new CapabilityDescriptorPlatform(
            "download-only-provider",
            [SupportedTag.Title],
            ["title", "cover", "ttmlLyrics", "syllableLyrics", "mysteryTag"],
            requiresAuth: true);
        var registry = new PortedPlatformRegistry(
            [writable, downloadOnly, new MusixmatchPlatform(environment)]);

        var supported = BuildRunnerPlatformTags(registry);
        Assert.Equal(new[] { SupportedTag.Title }, supported["download-only-provider"]);
        Assert.Contains(SupportedTag.TtmlLyrics, supported["writable-provider"]);
        Assert.Contains(SupportedTag.SyncedLyrics, supported["musixmatch"]);
        Assert.Contains(SupportedTag.UnsyncedLyrics, supported["musixmatch"]);
        Assert.Contains(SupportedTag.TtmlLyrics, supported["musixmatch"]);
        Assert.False(supported.ContainsKey("boomplay"));

        var eligible = RunnerEligibleTags(
            registry,
            "download-only-provider",
            ["title", "cover", "ttmlLyrics", "syllableLyrics", "mysteryTag"]);
        Assert.Equal(new[] { SupportedTag.Title }, eligible);

        // Selected descriptor writes remain eligible; an unselected but supported write does not.
        eligible = RunnerEligibleTags(registry, "writable-provider", ["title", "ttmlLyrics", "mysteryTag"]);
        Assert.Equal(new[] { SupportedTag.Title, SupportedTag.TtmlLyrics }, eligible.OrderBy(tag => tag.ToString()).ToArray());
        eligible = RunnerEligibleTags(registry, "writable-provider", ["artist", "albumArt"]);
        Assert.DoesNotContain(SupportedTag.Title, eligible);
        Assert.Equal(new[] { SupportedTag.AlbumArt, SupportedTag.Artist }, eligible.OrderBy(tag => tag.ToString()).ToArray());
    }

    [Fact]
    public async Task RegisteredProviderWriteCapabilities_AgreeBetweenServiceAndRunner()
    {
        var environment = new StubWebHostEnvironment();
        var platforms = CreateAllPlatforms().Where(platform => platform.Describe().Id != "boomplay").ToList();
        var caps = await LoadPlatformCapabilitiesAsync(CreateAutoTagService(platforms.ToArray()));
        var runnerTags = BuildRunnerPlatformTags(new PortedPlatformRegistry(platforms));

        Assert.Equal(platforms.Count, caps.Count);
        foreach (var descriptor in platforms.Select(platform => platform.Describe()))
        {
            Assert.True(runnerTags.TryGetValue(descriptor.Id, out var writable));
            Assert.True(caps.Contains(descriptor.Id));
            foreach (var tag in writable!)
            {
                Assert.True(CapabilityTags(caps[descriptor.Id]!).Contains(ToUiTagKey(tag)),
                    $"{descriptor.Id} runner write '{tag}' missing from service capabilities: "
                    + string.Join(",", CapabilityTags(caps[descriptor.Id]!).OrderBy(value => value)));
            }

            foreach (var advertised in CapabilityTags(caps[descriptor.Id]!))
            {
                Assert.True(writable!.Select(ToUiTagKey).Contains(advertised),
                    $"{descriptor.Id} advertises '{advertised}' as an AutoTag write it cannot execute");
            }
        }
    }

    private static AutoTagService CreateAutoTagService(params IAutoTagPlatform[] platforms)
    {
        var service = (AutoTagService)RuntimeHelpers.GetUninitializedObject(typeof(AutoTagService));
        var metadata = new AutoTagMetadataService(
            new PortedPlatformRegistry(platforms),
            NullLogger<AutoTagMetadataService>.Instance);
        void Set(string name, object value) => typeof(AutoTagService)
            .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(service, value);
        Set("_metadataService", metadata);
        Set("_logger", NullLogger<AutoTagService>.Instance);
        return service;
    }

    private static async Task<System.Collections.IDictionary> LoadPlatformCapabilitiesAsync(AutoTagService service)
    {
        var task = (Task)typeof(AutoTagService)
            .GetMethod("LoadPlatformCapabilitiesAsync", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(service, null)!;
        await task;
        return Assert.IsAssignableFrom<System.Collections.IDictionary>(
            task.GetType().GetProperty("Result")!.GetValue(task)!);
    }

    private static HashSet<string> CapabilityTags(object capability)
    {
        var type = capability.GetType();
        return Assert.IsAssignableFrom<HashSet<string>>(
            type.GetProperty("SupportedTags")!.GetValue(capability)!);
    }

    private static bool CapabilityRequiresAuth(object capability)
        => Assert.IsType<bool>(capability.GetType().GetProperty("RequiresAuth")!.GetValue(capability));

    private static Dictionary<string, HashSet<SupportedTag>> BuildRunnerPlatformTags(PortedPlatformRegistry registry)
    {
        var runner = (LocalAutoTagRunner)RuntimeHelpers.GetUninitializedObject(typeof(LocalAutoTagRunner));
        typeof(LocalAutoTagRunner)
            .GetField("_platformRegistry", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(runner, registry);
        return Assert.IsType<Dictionary<string, HashSet<SupportedTag>>>(typeof(LocalAutoTagRunner)
            .GetMethod("BuildPlatformSupportedTags", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(runner, null)!);
    }

    private static HashSet<SupportedTag> RunnerEligibleTags(
        PortedPlatformRegistry registry,
        string platform,
        IEnumerable<string> configTags)
    {
        var runnerType = typeof(LocalAutoTagRunner);
        var configType = runnerType.GetNestedType("AutoTagRunnerConfig", BindingFlags.NonPublic)!;
        var planType = runnerType.GetNestedType("AutoTagRunPlan", BindingFlags.NonPublic)!;
        var contextType = runnerType.GetNestedType("AutoTagFileRunContext", BindingFlags.NonPublic)!;
        var cacheType = runnerType.GetNestedType("JobMatchCacheState", BindingFlags.NonPublic)!;

        var config = Activator.CreateInstance(configType, nonPublic: true)!;
        configType.GetProperty("Tags")!.SetValue(config, configTags.ToList());
        var plan = Activator.CreateInstance(planType, nonPublic: true)!;
        planType.GetProperty("Config")!.SetValue(plan, config);
        planType.GetProperty("PlatformSupportedTags")!.SetValue(plan, BuildRunnerPlatformTags(registry));
        var context = Activator.CreateInstance(contextType, nonPublic: true)!;
        contextType.GetProperty("Plan")!.SetValue(context, plan);
        contextType.GetProperty("Platform")!.SetValue(context, platform);
        contextType.GetProperty("JobMatchCache")!.SetValue(context, Activator.CreateInstance(cacheType, nonPublic: true)!);

        var resolve = runnerType.GetMethod("ResolveConfiguredProviderTags", BindingFlags.NonPublic | BindingFlags.Static)!;
        return Assert.IsType<HashSet<SupportedTag>>(resolve.Invoke(null, [context])!);
    }

    private sealed class CapabilityDescriptorPlatform : IAutoTagPlatform
    {
        private readonly AutoTagPlatformDescriptor _descriptor;

        public CapabilityDescriptorPlatform(
            string id,
            IEnumerable<SupportedTag> supportedTags,
            IEnumerable<string> downloadTags,
            bool requiresAuth)
        {
            var info = new PlatformInfo
            {
                Id = id,
                RequiresAuth = requiresAuth,
                SupportedTags = supportedTags.ToList(),
                DownloadTags = downloadTags.ToList()
            };
            _descriptor = new AutoTagPlatformDescriptor
            {
                Id = id,
                RequiresAuth = requiresAuth,
                Platform = info,
                SupportedTags = info.SupportedTags,
                DownloadTags = info.DownloadTags
            };
        }

        public AutoTagPlatformDescriptor Describe() => _descriptor;
    }

    private static void AssertContainsAll(AutoTagPlatformDescriptor descriptor, params SupportedTag[] tags)
    {
        foreach (var tag in tags)
        {
            Assert.Contains(tag, descriptor.SupportedTags);
        }
    }

    private static IDictionary GetSupportedTagMap()
    {
        var field = typeof(LocalAutoTagRunner).GetField(
            "SupportedTagMap",
            BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("SupportedTagMap not found.");
        return Assert.IsAssignableFrom<IDictionary>(field.GetValue(null));
    }

    private static void AssertSwitchHandlesEveryTag(string source, string methodName, IReadOnlyCollection<SupportedTag> tags)
    {
        var body = ExtractMethodBody(source, methodName);
        foreach (var tag in tags)
        {
            Assert.Contains($"SupportedTag.{tag}", body);
        }
    }

    private static string ExtractMethodBody(string source, string methodName)
    {
        var methodStart = source.IndexOf($"private static bool {methodName}", StringComparison.Ordinal);
        if (methodStart < 0)
        {
            throw new InvalidOperationException($"{methodName} method body was not found.");
        }

        var bodyStart = source.IndexOf('{', methodStart);
        if (bodyStart < 0)
        {
            throw new InvalidOperationException($"{methodName} method body was not found.");
        }

        var depth = 0;
        for (var index = bodyStart; index < source.Length; index++)
        {
            if (source[index] == '{')
            {
                depth++;
            }
            else if (source[index] == '}')
            {
                depth--;
                if (depth == 0)
                {
                    return source[bodyStart..(index + 1)];
                }
            }
        }

        throw new InvalidOperationException($"{methodName} method body terminator was not found.");
    }

    private static string ExtractVoidMethodBody(string source, string methodName)
    {
        var methodStart = source.IndexOf($"private static void {methodName}", StringComparison.Ordinal);
        if (methodStart < 0)
        {
            throw new InvalidOperationException($"{methodName} method body was not found.");
        }

        var bodyStart = source.IndexOf('{', methodStart);
        var depth = 0;
        for (var index = bodyStart; index < source.Length; index++)
        {
            if (source[index] == '{')
            {
                depth++;
            }
            else if (source[index] == '}' && --depth == 0)
            {
                return source[bodyStart..(index + 1)];
            }
        }

        throw new InvalidOperationException($"{methodName} method body terminator was not found.");
    }

    private static string ExtractAnyMethodBody(string source, string methodName)
    {
        var name = source.IndexOf($"private static HashSet<SupportedTag> {methodName}(", StringComparison.Ordinal);
        if (name < 0)
        {
            throw new InvalidOperationException($"{methodName} method body was not found.");
        }

        var bodyStart = source.IndexOf('{', name);
        var depth = 0;
        for (var index = bodyStart; index < source.Length; index++)
        {
            if (source[index] == '{')
            {
                depth++;
            }
            else if (source[index] == '}' && --depth == 0)
            {
                return source[bodyStart..(index + 1)];
            }
        }

        throw new InvalidOperationException($"{methodName} method body terminator was not found.");
    }

    private static string ReadLocalAutoTagRunnerSource()
        => PartialSourceReader.ReadTypeSource("DeezSpoTag.Web", "Services", "AutoTag", "LocalAutoTagRunner.cs");

    private static AutoTagTrack InvokeMapper<TMatcher, TInput>(TInput input)
    {
        var method = typeof(TMatcher).GetMethod(
            "ToAutoTagTrack",
            BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException($"{typeof(TMatcher).Name}.ToAutoTagTrack not found.");
        return Assert.IsType<AutoTagTrack>(method.Invoke(null, [input]));
    }

    private static void AssertReturnedTagsAreOffered(AutoTagPlatformDescriptor descriptor, AutoTagTrack track)
    {
        var collect = typeof(LocalAutoTagRunner).GetMethod(
            "CollectAutoTagTags",
            BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("LocalAutoTagRunner.CollectAutoTagTags not found.");
        var returned = Assert.IsType<List<string>>(collect.Invoke(null, [track]));
        var map = GetSupportedTagMap();

        foreach (var tag in returned)
        {
            var mapped = Assert.IsType<SupportedTag>(map[tag]);
            Assert.Contains(mapped, descriptor.SupportedTags);
        }
    }

    private static bool IsLyricsTag(SupportedTag tag)
        => tag is SupportedTag.SyncedLyrics or SupportedTag.UnsyncedLyrics or SupportedTag.TtmlLyrics;

    private static bool IsLyricsTagKey(string tag)
        => tag.Equals("lyrics", StringComparison.OrdinalIgnoreCase)
           || tag.Equals("unsyncedLyrics", StringComparison.OrdinalIgnoreCase)
           || tag.Equals("syncedLyrics", StringComparison.OrdinalIgnoreCase)
           || tag.Equals("ttmlLyrics", StringComparison.OrdinalIgnoreCase);

    private static string ToUiTagKey(SupportedTag tag)
        => tag switch
        {
            SupportedTag.BPM => "bpm",
            SupportedTag.URL => "url",
            SupportedTag.ISRC => "isrc",
            _ => char.ToLowerInvariant(tag.ToString()[0]) + tag.ToString()[1..]
        };

    private static string ExtractConstArray(string source, string marker)
    {
        var start = source.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
        {
            throw new InvalidOperationException($"{marker} was not found.");
        }

        var end = source.IndexOf("];", start, StringComparison.Ordinal);
        if (end < 0)
        {
            throw new InvalidOperationException($"{marker} terminator was not found.");
        }

        return source[start..(end + 2)];
    }

    private static IReadOnlyList<IAutoTagPlatform> CreateAllPlatforms()
    {
        var environment = new StubWebHostEnvironment();
        return
        [
            new MusicBrainzPlatform(environment),
            new ShazamPlatform(environment),
            new BandcampPlatform(environment),
            new BpmSupremePlatform(environment),
            new AudiomackPlatform(environment),
            new SoundcloudPlatform(environment),
            new ItunesPlatform(environment),
            new MusixmatchPlatform(environment),
            new LrclibPlatform(environment),
            new YouLyPlusPlatform(environment),
            new BetterLyricsPlatform(environment),
            new SpotifyPlatform(environment),
            new LastFmPlatform(environment),
            new DeezerPlatform(environment),
            new BoomplayPlatform(environment),
            new BeatportPlatform(environment),
            new DiscogsPlatform(environment),
            new TraxsourcePlatform(environment)
        ];
    }

    private static string ResolveRepoRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current != null && !Directory.Exists(Path.Combine(current.FullName, "DeezSpoTag.Web")))
        {
            current = current.Parent;
        }

        return current?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    private sealed class StubWebHostEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "DeezSpoTag.Tests";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = Path.GetTempPath();
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
