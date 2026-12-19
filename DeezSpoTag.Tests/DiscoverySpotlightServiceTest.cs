using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Services.Library;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Services.Audiomack;
using DeezSpoTag.Web.Services.DiscoverySpotlight;
using Xunit;

namespace DeezSpoTag.Tests;

[Collection("DataRoot Environment")]
public sealed class DiscoverySpotlightServiceTest
{
    [Fact]
    public void NormalizeCategoriesDefaultsToPhaseOneAndIgnoresUnknown()
    {
        var defaults = DiscoverySpotlightService.NormalizeCategories(null);
        Assert.Equal(DiscoverySpotlightCategories.PhaseOne.Count, defaults.Count);

        var subset = DiscoverySpotlightService.NormalizeCategories(new List<string> { "Soundtrack", "bogus", "mood" });
        Assert.Equal(new[] { "mood", "soundtrack" }, subset.OrderBy(value => value, StringComparer.Ordinal).ToArray());

        // Pre-recommendation untouched default lists gain the new category.
        var legacyDefaults = DiscoverySpotlightService.NormalizeCategories(new List<string>
        {
            "soundtrack", "release", "watchlist", "catalogue", "rediscovery",
            "genre", "style", "mood", "trending", "personalized", "regional"
        });
        Assert.Contains("recommendation", legacyDefaults);
    }

    [Fact]
    public void SelectCandidatesKeepsAtMostTwoPerSectionAndRepresentsEveryCategory()
    {
        var candidates = new List<DiscoveryCandidate>
        {
            new() { Id = "a", CanonicalKey = "a", Category = "trending", SourceSection = "spotify:trending-songs", Score = 90, Title = "A" },
            new() { Id = "b", CanonicalKey = "b", Category = "trending", SourceSection = "spotify:trending-songs", Score = 80, Title = "B" },
            new() { Id = "d", CanonicalKey = "d", Category = "trending", SourceSection = "spotify:trending-songs", Score = 70, Title = "D" },
            new() { Id = "c", CanonicalKey = "c", Category = "soundtrack", SourceSection = "soundtrack:plex:1", Score = 10, Title = "C" }
        };

        var selected = DiscoverySpotlightService.SelectCandidates(candidates);

        Assert.Equal(new[] { "A", "B", "C" }, selected.Select(candidate => candidate.Title).OrderBy(title => title, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void SelectCandidatesRotatesSectionMembershipAcrossGenerations()
    {
        var candidates = new List<DiscoveryCandidate>
        {
            new() { Id = "a", CanonicalKey = "a", Category = "trending", SourceSection = "s1", Score = 90, Title = "A" },
            new() { Id = "b", CanonicalKey = "b", Category = "trending", SourceSection = "s1", Score = 80, Title = "B" },
            new() { Id = "c", CanonicalKey = "c", Category = "trending", SourceSection = "s1", Score = 70, Title = "C" },
            new() { Id = "d", CanonicalKey = "d", Category = "trending", SourceSection = "s1", Score = 60, Title = "D" }
        };

        var unrotated = DiscoverySpotlightService.SelectCandidates(candidates);
        Assert.Equal(new[] { "A", "B" }, unrotated.Select(candidate => candidate.Title).OrderBy(title => title, StringComparer.Ordinal).ToArray());

        // Seed 1 rotates the section's ranked list by one before taking
        // two, so the next generation surfaces that section's other items.
        var rotated = DiscoverySpotlightService.SelectCandidates(candidates, rotationSeed: 1);
        Assert.Equal(new[] { "B", "C" }, rotated.Select(candidate => candidate.Title).OrderBy(title => title, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void SelectCandidatesRotatesPicksAcrossGenerations()
    {
        var candidates = new List<DiscoveryCandidate>
        {
            new() { Id = "a", CanonicalKey = "a", Category = "trending", SourceSection = "s1", Score = 90, Title = "A" },
            new() { Id = "b", CanonicalKey = "b", Category = "trending", SourceSection = "s2", Score = 80, Title = "B" },
            new() { Id = "c", CanonicalKey = "c", Category = "trending", SourceSection = "s3", Score = 70, Title = "C" }
        };

        var unrotated = DiscoverySpotlightService.SelectCandidates(candidates);
        Assert.Equal(new[] { "A", "B", "C" }, unrotated.Select(candidate => candidate.Title).ToArray());

        var rotated = DiscoverySpotlightService.SelectCandidates(candidates, rotationSeed: 1);
        Assert.Equal(new[] { "B", "C", "A" }, rotated.Select(candidate => candidate.Title).ToArray());

        // Rotation changes order only: the same pool is selected.
        Assert.Equal(
            unrotated.Select(candidate => candidate.Id).OrderBy(id => id, StringComparer.Ordinal).ToArray(),
            rotated.Select(candidate => candidate.Id).OrderBy(id => id, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void SelectCandidatesCategoryCapKeepsRotatedPicksNotJustTopScores()
    {
        // Four trending sections, two picks each after the per-section cap,
        // scores descending across sections. With the default category cap
        // of 6, taking top scores first would always keep sections 1-3 and
        // drop section 4 at every seed.
        var candidates = new List<DiscoveryCandidate>();
        var scores = new[] { 100, 99, 90, 89, 80, 79, 70, 69 };
        for (var i = 0; i < scores.Length; i++)
        {
            candidates.Add(new DiscoveryCandidate
            {
                Id = $"c{i}", CanonicalKey = $"c{i}", Category = "trending",
                SourceSection = $"s{i / 2 + 1}", Score = scores[i], Title = $"C{i}"
            });
        }

        var unrotated = DiscoverySpotlightService.SelectCandidates(candidates);
        Assert.Equal(new[] { "C0", "C1", "C2", "C3", "C4", "C5" },
            unrotated.Select(c => c.Title).ToArray());

        var rotated = DiscoverySpotlightService.SelectCandidates(candidates, rotationSeed: 1);
        // Rotation moves the top score out of the capped window and lets
        // the lowest-scored section's pick survive instead.
        Assert.DoesNotContain("C0", rotated.Select(c => c.Title));
        Assert.Contains("C6", rotated.Select(c => c.Title));
        Assert.Equal(6, rotated.Count);
    }

    [Fact]
    public void ApplePoolIncludesDeeperChartItemsForRotation()
    {
        var trendingItems = new JsonArray();
        for (var i = 1; i <= 14; i++)
        {
            trendingItems.Add(new JsonObject
            {
                ["id"] = i.ToString(), ["title"] = $"Song {i}", ["artist"] = "Artist",
                ["coverUrl"] = "/a.png", ["type"] = "track", ["target"] = $"/song/{i}"
            });
        }

        var videoItems = new JsonArray();
        for (var i = 1; i <= 10; i++)
        {
            videoItems.Add(new JsonObject
            {
                ["id"] = (100 + i).ToString(), ["title"] = $"Video {i}", ["artist"] = "Artist",
                ["image"] = "/v.png", ["type"] = "video", ["target"] = $"/video/{i}"
            });
        }

        var sections = new JsonArray
        {
            new JsonObject { ["role"] = "trending", ["title"] = "Trending Songs", ["items"] = trendingItems },
            new JsonObject { ["role"] = "videos", ["title"] = "Music Videos", ["items"] = videoItems }
        };

        var candidates = DiscoverySpotlightService.BuildAppleCandidates(sections);

        Assert.Equal(12, candidates.Count(c => c.SourceSection == "apple:trending"));
        Assert.Equal(8, candidates.Count(c => c.SourceSection == "apple:videos"));
    }

    [Fact]
    public void MelodayMixesSurfaceOnlyWhenGeneratedToday()
    {
        var now = new DateTimeOffset(2026, 12, 12, 18, 0, 0, TimeSpan.Zero);
        Assert.True(DiscoverySpotlightService.IsMixGeneratedToday(now.AddHours(-3), now));
        Assert.False(DiscoverySpotlightService.IsMixGeneratedToday(now.AddDays(-1), now));
        Assert.False(DiscoverySpotlightService.IsMixGeneratedToday(now.AddDays(-7), now));
    }

    [Fact]
    public void HeroCandidatesShareOneEightHourCachePeriod()
    {
        Assert.Equal(TimeSpan.FromHours(8), DiscoverySpotlightService.CacheTtl);
    }

    [Fact]
    public void PersistedGenerationRoundTripsCandidatesForRestartFirstPaint()
    {
        var response = new DiscoverySpotlightResponse
        {
            Enabled = true,
            GeneratedAtUtc = new DateTimeOffset(2026, 12, 13, 8, 0, 0, TimeSpan.Zero),
            Candidates = new List<DiscoveryCandidate>
            {
                new()
                {
                    Id = "srv-1", CanonicalKey = "spotify:track:1", Category = "trending",
                    Title = "Restart First", ArtworkUrl = "/art.png", Score = 42,
                    Actions = new List<DiscoveryAction> { new() { Label = "Explore", Href = "/Tracklist?id=1" } }
                }
            }
        };

        var json = DiscoverySpotlightService.SerializePersistedGeneration(response);

        Assert.True(DiscoverySpotlightService.TryDeserializePersistedGeneration(json, out var restored));
        Assert.NotNull(restored);
        Assert.Equal(response.GeneratedAtUtc, restored!.GeneratedAtUtc);
        Assert.Single(restored.Candidates);
        Assert.Equal("Restart First", restored.Candidates[0].Title);
        Assert.Equal("/art.png", restored.Candidates[0].ArtworkUrl);
        Assert.Equal("Explore", Assert.Single(restored.Candidates[0].Actions).Label);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"enabled\":false,\"candidates\":[{\"title\":\"x\"}]}")]
    [InlineData("{\"enabled\":true,\"candidates\":[]}")]
    public void PersistedGenerationRejectsEmptyOrDisabledPayloads(string? json)
    {
        Assert.False(DiscoverySpotlightService.TryDeserializePersistedGeneration(json, out var restored));
        Assert.Null(restored);
    }

    [Fact]
    public void GenerationIdentityAndExpiryAreStable()
    {
        var generated = new DateTimeOffset(2026, 12, 13, 8, 0, 0, TimeSpan.Zero);
        var response = new DiscoverySpotlightResponse { GeneratedAtUtc = generated };

        DiscoverySpotlightService.EnsureGenerationIdentity(response);

        Assert.False(string.IsNullOrWhiteSpace(response.GenerationId));
        Assert.Equal(generated.AddHours(4), response.ExpiresAtUtc);
        Assert.False(DiscoverySpotlightService.IsExpired(response, generated.AddHours(4).AddSeconds(-1)));
        Assert.True(DiscoverySpotlightService.IsExpired(response, generated.AddHours(4)));
        Assert.True(DiscoverySpotlightService.GenerationMatches(response, response.GenerationId));
        Assert.False(DiscoverySpotlightService.GenerationMatches(response, "gen-other"));
        Assert.False(DiscoverySpotlightService.GenerationMatches(response, null));
    }

    [Theory]
    [InlineData(0, 30, 5.5)]
    [InlineData(5, 59, 1.0 / 60)]
    [InlineData(23, 0, 7.0)]
    public void QuietEndDelayResumesAtSixAm(int hour, int minute, double expectedHours)
    {
        var localNow = new DateTime(2026, 12, 12, hour, minute, 0, DateTimeKind.Local);
        var delay = DiscoverySpotlightService.QuietEndDelay(localNow);
        Assert.True(Math.Abs((delay - TimeSpan.FromHours(expectedHours)).TotalSeconds) <= 1,
            $"expected delay {TimeSpan.FromHours(expectedHours)}, got {delay}");
    }

    [Fact]
    public void ScopeKeyIsolatesUsersAndMarkets()
    {
        var settings = new DeezSpoTagSettings { DeezerCountry = "ke", DeezerLanguage = "en", YouTubeMusicCountry = "us" };
        var alice = DiscoverySpotlightService.BuildScopeKey(settings, "alice");
        var bob = DiscoverySpotlightService.BuildScopeKey(settings, "bob");
        var anon = DiscoverySpotlightService.BuildScopeKey(settings, null);
        Assert.NotEqual(alice, bob);
        Assert.StartsWith("default|", anon, StringComparison.Ordinal);
        Assert.Contains("KE", alice, StringComparison.Ordinal);

        settings.DeezerCountry = "ng";
        Assert.NotEqual(alice, DiscoverySpotlightService.BuildScopeKey(settings, "alice"));
    }

    [Fact]
    public async Task HistoryRepositoryPersistsImpressionsPerGeneration()
    {
        var previous = Environment.GetEnvironmentVariable("LIBRARY_DB");
        var directory = Directory.CreateDirectory(Path.Join(Path.GetTempPath(), "deezspotag-history-" + Guid.NewGuid().ToString("N")));
        var dbPath = Path.Join(directory.FullName, "history.db");
        try
        {
            Environment.SetEnvironmentVariable("LIBRARY_DB", dbPath);
            var repository = new DiscoverySpotlightHistoryRepository(
                new ConfigurationBuilder().Build(),
                NullLogger<DiscoverySpotlightHistoryRepository>.Instance);

            Assert.True(await repository.RecordAsync("user-1", "gen-1", "key-a", CancellationToken.None));
            // Idempotent retry still reports the impression as recorded.
            Assert.True(await repository.RecordAsync("user-1", "gen-1", "key-a", CancellationToken.None));
            Assert.Equal(1, await repository.ImportAsync("user-1", "gen-1", new[] { "key-b", "key-b", "" }, CancellationToken.None));
            var seen = await repository.GetSeenKeysAsync("user-1", "gen-1", CancellationToken.None);
            Assert.Equal(new HashSet<string> { "key-a", "key-b" }, seen);
            Assert.Empty(await repository.GetSeenKeysAsync("user-2", "gen-1", CancellationToken.None));

            // Rollover: recording under gen-2 prunes gen-1 history.
            Assert.True(await repository.RecordAsync("user-1", "gen-2", "key-c", CancellationToken.None));
            Assert.Empty(await repository.GetSeenKeysAsync("user-1", "gen-1", CancellationToken.None));
            Assert.Equal(new HashSet<string> { "key-c" }, await repository.GetSeenKeysAsync("user-1", "gen-2", CancellationToken.None));
        }
        finally
        {
            Environment.SetEnvironmentVariable("LIBRARY_DB", previous);
            try { Directory.Delete(directory.FullName, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public void AppleSectionsMapTrendingAndVideosToCandidates()
    {
        var sections = new JsonArray
        {
            new JsonObject
            {
                ["role"] = "trending", ["title"] = "Trending Songs",
                ["items"] = new JsonArray
                {
                    new JsonObject { ["id"] = "111", ["title"] = "Song One", ["subtitle"] = "Artist", ["coverUrl"] = "/a.png", ["type"] = "track", ["target"] = "/song/111" }
                }
            },
            new JsonObject
            {
                ["role"] = "videos", ["title"] = "Music Videos",
                ["items"] = new JsonArray
                {
                    new JsonObject { ["id"] = "222", ["title"] = "Video One", ["artist"] = "Artist", ["image"] = "/v.png", ["type"] = "video", ["target"] = "/video/222" }
                }
            }
        };

        var candidates = DiscoverySpotlightService.BuildAppleCandidates(sections);

        Assert.Equal(2, candidates.Count);
        Assert.Contains(candidates, c => c.CanonicalKey == "apple:track:111" && c.Layout == "standard");
        var video = Assert.Single(candidates, c => c.CanonicalKey == "apple:video:222");
        Assert.Equal("cinema", video.Layout);
        Assert.Contains("id=222&type=video&source=apple", video.Actions[0].Href, StringComparison.Ordinal);
        Assert.Contains("video%2F222", video.Actions[0].Href, StringComparison.Ordinal);
    }

    [Fact]
    public void YouTubeTrendingPayloadMapsSectionsWithInlinePlayAction()
    {
        var payload = new JsonObject
        {
            ["country"] = "KE",
            ["sections"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "trending",
                    ["items"] = new JsonArray
                    {
                        new JsonObject { ["id"] = "abc123XYZ_-", ["title"] = "Track One", ["artist"] = "Artist", ["coverUrl"] = "/t.png", ["type"] = "track" },
                        new JsonObject { ["id"] = "playlist-1", ["browseId"] = "PL123", ["title"] = "Mix", ["type"] = "playlist" }
                    }
                }
            }
        };

        var candidates = DiscoverySpotlightService.BuildYouTubeTrendingCandidates(payload, "KE");

        Assert.Equal(2, candidates.Count);
        var first = candidates[0];
        Assert.Equal("ytmusic:track:abc123XYZ_-", first.CanonicalKey);
        Assert.Equal("regional", first.Category);
        Assert.Equal("abc123XYZ_-", first.Actions[0].YoutubeId);
        Assert.Equal("Track One", first.Actions[0].TrackTitle);
        Assert.Contains("source=ytmusic", candidates[1].Actions[0].Href, StringComparison.Ordinal);
        Assert.Null(candidates[1].Actions[0].YoutubeId);
    }

    [Fact]
    public void DeezerHomePageMapsDiscoverSectionDefensively()
    {
        var page = JObject.Parse("""
            { "sections": [
                { "title": "Made for you", "items": [ { "id": 1, "title": "Skip" } ] },
                { "title": "Discover weekly", "items": [
                    { "id": 42, "title": "Album One", "type": "album", "picture_xl": "/x.png", "artist": { "name": "Artist" } },
                    { "title": "No Id Album", "image": "/y.png" },
                    { "id": "66", "title": "50 Cent", "type": "artist", "subtitle": "7 903 237 fans", "target": "/artist/66",
                      "pictures": [{ "md5": "58da3cca2d598e43c7a7823cf75277e5", "type": "artist" }],
                      "data": { "ART_PICTURE": "58da3cca2d598e43c7a7823cf75277e5" } },
                    { "id": "999", "title": "No Artwork Item", "type": "album" }
                ] }
            ] }
            """);

        var candidates = DiscoverySpotlightService.BuildDeezerDiscoverCandidates(page);

        // The no-artwork item is skipped rather than published as a blank slide.
        Assert.Equal(3, candidates.Count);
        Assert.Equal("deezer:album:42", candidates[0].CanonicalKey);
        Assert.Equal("Artist", candidates[0].Subtitle);
        Assert.Equal("/x.png", candidates[0].ArtworkUrl);
        Assert.Equal("recommendation", candidates[1].Category);
        var artist = candidates[2];
        Assert.Equal("deezer:artist:66", artist.CanonicalKey);
        Assert.Equal("https://e-cdns-images.dzcdn.net/images/artist/58da3cca2d598e43c7a7823cf75277e5/1000x1000-000000-80-0-0.jpg", artist.ArtworkUrl);
        Assert.Equal("/Artist?id=66&source=deezer", artist.Actions[0].Href);
    }

    [Fact]
    public void AudiomackCandidatesMapChartSongsAndPlaylistsAndSkipArtworkless()
    {
        var songs = new[]
        {
            new AudiomackSongCandidate(
                Id: "123", Title: "Chart Song", Artist: "Chart Artist", Album: "Album",
                Genre: "Hip-Hop", Mood: null, Isrc: null, Label: null, DurationSeconds: 200,
                ArtworkUrl: "https://audiomack.com/art.jpg", ReleasedDate: null,
                Url: "https://audiomack.com/artist/song/chart-song", UrlSlug: "chart-song",
                ArtistSlug: "artist", UploaderName: "Uploader", AlbumId: null),
            new AudiomackSongCandidate(
                Id: "124", Title: "No Artwork", Artist: "Artist", Album: null,
                Genre: null, Mood: null, Isrc: null, Label: null, DurationSeconds: null,
                ArtworkUrl: null, ReleasedDate: null, Url: null, UrlSlug: null,
                ArtistSlug: null, UploaderName: null, AlbumId: null)
        };
        var playlists = new[]
        {
            new AudiomackPlaylistCandidate(
                Id: "77", Title: "Top Mix", ArtistName: "Curator", ArtistSlug: "curator",
                UrlSlug: "top-mix", Genre: "Rap", Image: "https://audiomack.com/mix.jpg",
                TrackCount: 25, Url: null)
        };

        var candidates = DiscoverySpotlightService.BuildAudiomackCandidates(songs, playlists, "ke");

        Assert.Equal(2, candidates.Count);
        var song = candidates[0];
        Assert.Equal("audiomack:track:123", song.CanonicalKey);
        Assert.Equal("audiomack", song.Provider);
        Assert.Equal("trending", song.Category);
        Assert.Equal("Trending in KE", song.Eyebrow);
        Assert.Contains("type=track&source=audiomack", song.Actions[0].Href, StringComparison.Ordinal);
        var playlist = candidates[1];
        Assert.Equal("audiomack:playlist:77", playlist.CanonicalKey);
        Assert.Equal("25 tracks", playlist.Description);
        Assert.Contains("type=playlist&source=audiomack", playlist.Actions[0].Href, StringComparison.Ordinal);
        Assert.Contains("audiomack.com%2Fcurator%2Fplaylist%2Ftop-mix", playlist.Actions[0].Href, StringComparison.Ordinal);
    }

    [Fact]
    public void LocalLibraryFilterExcludesOwnedContentAndKeepsDiscovery()
    {
        var localKeys = new HashSet<string>(StringComparer.Ordinal)
        {
            DiscoverySpotlightService.LocalContentKey("A Side of Me", "Nikita Kering'"),
            DiscoverySpotlightService.LocalContentKey("Too Cool to Care", "New Boyz"),
            DiscoverySpotlightService.LocalContentKey("Owned Song", "Owned Artist"),
            DiscoverySpotlightService.LocalContentKey("Owned Album", "Album Artist")
        };
        DiscoveryCandidate Make(string title, string subtitle, string provider = "deezer", string key = "k") => new()
        {
            Title = title, Subtitle = subtitle, Provider = provider, CanonicalKey = key
        };

        // Library-provider slides (rediscovery / genre / mood) are always owned content.
        Assert.True(DiscoverySpotlightService.IsInLocalLibrary(
            Make("Anything", "Anyone", provider: "library", key: "library:album:1"), localKeys));
        Assert.True(DiscoverySpotlightService.IsInLocalLibrary(
            Make("Anything", "Anyone", provider: "deezer", key: "library:album:2"), localKeys));
        // Owned track/album matches, including featuring and multi-artist subtitles.
        Assert.True(DiscoverySpotlightService.IsInLocalLibrary(Make("Owned Song", "Owned Artist"), localKeys));
        Assert.True(DiscoverySpotlightService.IsInLocalLibrary(Make("Owned Song", "Someone Else feat. Owned Artist"), localKeys));
        Assert.True(DiscoverySpotlightService.IsInLocalLibrary(Make("Owned Album", "Album Artist & Friend"), localKeys));
        // Not owned: same title different artist, unknown track, artist-only slides.
        Assert.False(DiscoverySpotlightService.IsInLocalLibrary(Make("Owned Song", "Different Artist"), localKeys));
        Assert.False(DiscoverySpotlightService.IsInLocalLibrary(Make("Brand New", "Owned Artist"), localKeys));
        Assert.False(DiscoverySpotlightService.IsInLocalLibrary(Make("Owned Artist", "1 000 000 fans"), localKeys));
        Assert.False(DiscoverySpotlightService.IsInLocalLibrary(Make("Owned Song", "Owned Artist"), null));

        var filtered = DiscoverySpotlightService.FilterOutLocalLibraryContent(new[]
        {
            Make("A Side of Me", "Nikita Kering'"),
            Make("Fresh Find", "New Artist"),
            Make("Genre", "Owned Artist", provider: "library")
        }, localKeys);
        Assert.Equal(new[] { "Fresh Find" }, filtered.Select(c => c.Title).ToArray());
    }

    [Theory]
    [InlineData(0, 0, true)]
    [InlineData(3, 30, true)]
    [InlineData(5, 59, true)]
    [InlineData(6, 0, false)]
    [InlineData(12, 0, false)]
    [InlineData(23, 59, false)]
    public void HeroDoesNotUpdateBetweenMidnightAndSixAm(int hour, int minute, bool expected)
    {
        var localNow = new DateTime(2026, 12, 12, hour, minute, 0, DateTimeKind.Local);
        Assert.Equal(expected, DiscoverySpotlightService.IsQuietHours(localNow));
    }

    [Fact]
    public void DailyRecommendationSurfacesTheEntireTodaysPlaylist()
    {
        var today = new DateOnly(2026, 12, 12);
        var generated = new DateTimeOffset(2026, 12, 12, 6, 0, 0, TimeSpan.Zero);
        var stations = new[]
        {
            DailyStation("daily-rotation:l7:f1", trackCount: 20, today, generated),
            DailyStation("daily-rotation:l7:f2", trackCount: 48, today, generated.AddHours(1)),
            // Largest but dated yesterday: not today's playlist.
            DailyStation("daily-rotation:l7:f3", trackCount: 99, today.AddDays(-1), generated.AddDays(-1)),
            // Today's but still generating: not a complete playlist yet.
            DailyStation("daily-rotation:l7:f4", trackCount: 60, today, generated, status: "generating"),
            WeeklyStation("weekly-rotation:l7:f1:weekly-similar-artists", trackCount: 80, generated.AddHours(2))
        };

        var selected = DiscoverySpotlightService.SelectDailyPlaylistStation(stations, today);

        Assert.NotNull(selected);
        Assert.Equal("daily-rotation:l7:f2", selected.Id);
        Assert.Equal(48, selected.TrackCount);

        // Without an explicit daily date, a station generated today (local) still qualifies.
        var undated = new[] { DailyStation("daily-rotation:l7:f9", trackCount: 12, null, DateTimeOffset.Now) };
        Assert.Equal("daily-rotation:l7:f9", DiscoverySpotlightService.SelectDailyPlaylistStation(undated, DateOnly.FromDateTime(DateTime.Now))?.Id);
        Assert.Null(DiscoverySpotlightService.SelectDailyPlaylistStation(Array.Empty<RecommendationStationDto>(), today));
    }

    [Fact]
    public void WeeklyRecommendationSelectionIgnoresDailyStations()
    {
        var generated = new DateTimeOffset(2026, 12, 12, 6, 0, 0, TimeSpan.Zero);
        var stations = new[]
        {
            WeeklyStation("weekly-rotation:l7:f1:weekly-missing-favourites", trackCount: 30, generated),
            WeeklyStation("weekly-rotation:l7:f1:weekly-similar-artists", trackCount: 25, generated.AddDays(2)),
            DailyStation("daily-rotation:l7:f1", trackCount: 90, new DateOnly(2026, 12, 12), generated.AddDays(3))
        };

        var selected = DiscoverySpotlightService.SelectWeeklyStation(stations);

        Assert.NotNull(selected);
        Assert.Equal("weekly-rotation:l7:f1:weekly-similar-artists", selected.Id);
    }

    private static RecommendationStationDto DailyStation(
        string id, int trackCount, DateOnly? dailyDate, DateTimeOffset generated, string status = "ready") => new(
            Id: id,
            Name: "Recommendations - AltB",
            Description: "Daily recommendations.",
            Type: "daily-rotation",
            Value: "AltB",
            TrackCount: trackCount,
            Status: status,
            GeneratedAtUtc: generated,
            Cadence: "daily",
            DailyDateLocal: dailyDate);

    private static RecommendationStationDto WeeklyStation(string id, int trackCount, DateTimeOffset generated) => new(
        Id: id,
        Name: "Recommendations - AltB",
        Description: "Weekly recommendations.",
        Type: "weekly-similar-artists",
        Value: "AltB",
        TrackCount: trackCount,
        Status: "ready",
        GeneratedAtUtc: generated,
        Cadence: "weekly");

    [Fact]
    public void SoundtrackEligibilityRequiresConnectedEnabledSeenLibrary()
    {
        var settings = SoundtrackSettings(
            ("plex", SoundtrackLibrary("1", enabled: true, ignored: false, seen: true)),
            ("plex", SoundtrackLibrary("2", enabled: false, ignored: false, seen: true)),
            ("plex", SoundtrackLibrary("3", enabled: true, ignored: true, seen: true)),
            ("plex", SoundtrackLibrary("4", enabled: true, ignored: false, seen: false)),
            ("plex", SoundtrackLibrary("5", enabled: true, ignored: false, seen: true, seenDaysAgo: 90)),
            ("jellyfin", SoundtrackLibrary("9", enabled: true, ignored: false, seen: true)));

        var connected = DiscoverySpotlightService.ResolveEligibleSoundtrackLibraries(settings, ConnectedAuth());
        // Library 5 remains eligible: the Soundtracks tab has no separate
        // 35-day freshness rule beyond the library having been seen.
        Assert.Equal(new[] { "1", "5", "9" }, connected.Select(library => library.LibraryId).OrderBy(id => id, StringComparer.Ordinal).ToArray());

        var disconnected = DiscoverySpotlightService.ResolveEligibleSoundtrackLibraries(
            settings,
            new PlatformAuthState { Plex = new PlexAuth { Url = "http://plex.local" } });
        Assert.Empty(disconnected);
    }

    [Fact]
    public void SoundtrackImageProxyStripsServerTokens()
    {
        var plex = DiscoverySpotlightService.BuildSoundtrackImageProxyUrl(
            "plex",
            "https://plex.local:32400/library/metadata/42/thumb?X-Plex-Token=secret&size=500");
        Assert.Equal(
            "/api/media-server/soundtracks/image?serverType=plex&path=%2Flibrary%2Fmetadata%2F42%2Fthumb%3Fsize%3D500",
            plex);

        var jellyfin = DiscoverySpotlightService.BuildSoundtrackImageProxyUrl(
            "jellyfin",
            "https://jellyfin.local/Items/7/Images/Primary?api_key=secret&maxHeight=500");
        Assert.Contains("serverType=jellyfin", jellyfin, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", jellyfin, StringComparison.Ordinal);
    }

    [Fact]
    public void SoundtrackCandidatesComeOnlyFromResolvedCachedRowsWithTheirOwnPosters()
    {
        var rows = new List<MediaServerSoundtrackItemDto>
        {
            SoundtrackRow(
                "plex", "movies", MediaServerSoundtrackConstants.MovieCategory, "42", "The Matrix",
                "https://plex.local:32400/library/metadata/42/thumb?X-Plex-Token=secret&size=500",
                "album", "123", "The Matrix (Original Motion Picture Soundtrack)", null,
                "https://images.example.test/matrix-cover.jpg", year: 1999, provider: "deezer"),
            SoundtrackRow(
                "jellyfin", "shows", MediaServerSoundtrackConstants.TvShowCategory, "7", "Example Show",
                "https://jellyfin.local/Items/7/Images/Primary?api_key=secret&maxHeight=500",
                "spotify_album", null, "Example Show (Original Soundtrack)",
                "https://open.spotify.com/album/abc123XYZ", "https://images.example.test/show-cover.jpg",
                year: 2023),
            // Pending search result, even with an ID present, is not a resolved soundtrack.
            SoundtrackRow(
                "plex", "movies", MediaServerSoundtrackConstants.MovieCategory, "search-1", "Unresolved",
                "/library/metadata/search-1/thumb", "search", "999", "Unresolved result", null, null),
            // A posterless row must not fall back to the matched album cover.
            SoundtrackRow(
                "plex", "movies", MediaServerSoundtrackConstants.MovieCategory, "posterless", "No Poster",
                null, "album", "456", "No Poster Soundtrack", null, "https://images.example.test/posterless-cover.jpg"),
            SoundtrackRow(
                "jellyfin", "shows", MediaServerSoundtrackConstants.TvShowCategory, "inactive", "Inactive Show",
                "/Items/inactive/Images/Primary", "album", "789", "Inactive Soundtrack", null, null, isActive: false),
            SoundtrackRow(
                "plex", "movies", MediaServerSoundtrackConstants.MovieCategory, "track-1", "Single Track Match",
                "/library/metadata/track-1/thumb", "track", "111", "Single Track", null, null),
            // Spotlight consumes the tab's top-level movie/show rows only.
            SoundtrackRow(
                "jellyfin", "shows", MediaServerSoundtrackConstants.TvSeasonCategory, "season-1", "Season 1",
                "/Items/season-1/Images/Primary", "album", "222", "Season Soundtrack", null, null),
            // A resolved row from a library that is not currently eligible is filtered out.
            SoundtrackRow(
                "plex", "disabled", MediaServerSoundtrackConstants.MovieCategory, "disabled-1", "Disabled Library Movie",
                "/library/metadata/disabled-1/thumb", "album", "333", "Disabled Soundtrack", null, null)
        };

        var candidates = DiscoverySpotlightService.BuildSoundtrackCandidates(
            rows,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "plex:movies", "jellyfin:shows" });

        Assert.Equal(2, candidates.Count);
        var movie = candidates[0];
        Assert.Equal("The Matrix (1999)", movie.Title);
        Assert.Equal(
            "/api/media-server/soundtracks/image?serverType=plex&path=%2Flibrary%2Fmetadata%2F42%2Fthumb%3Fsize%3D500",
            movie.ArtworkUrl);
        Assert.Equal(movie.ArtworkUrl, movie.BackdropUrl);
        Assert.Empty(movie.CollageUrls);
        Assert.DoesNotContain("matrix-cover", string.Join(" ", movie.ArtworkUrl, movie.BackdropUrl), StringComparison.Ordinal);
        Assert.Equal(new[] { "Explore soundtrack", "View in Soundtracks" }, movie.Actions.Select(action => action.Label).ToArray());
        Assert.Equal("/Tracklist?id=123&type=album&source=deezer", movie.Actions[0].Href);
        Assert.Equal("/MediaManagement?tab=soundtracks-content", movie.Actions[1].Href);
        Assert.DoesNotContain("/Search?term=", string.Join(" ", movie.Actions.Select(action => action.Href)), StringComparison.Ordinal);

        var show = candidates[1];
        Assert.Equal("Example Show (2023)", show.Title);
        Assert.Contains("/api/media-server/soundtracks/image?serverType=jellyfin", show.ArtworkUrl, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", show.ArtworkUrl, StringComparison.Ordinal);
        Assert.DoesNotContain("show-cover", show.ArtworkUrl, StringComparison.Ordinal);
        Assert.Equal("/Tracklist?id=abc123XYZ&type=album&source=spotify", show.Actions[0].Href);
    }

    [Fact]
    public void SampleArtistsWrapsAroundTheCatalogue()
    {
        var artists = Enumerable.Range(1, 5)
            .Select(id => new ArtistDto(id, $"Artist {id}", true, null, null))
            .ToList();
        var sample = DiscoverySpotlightService.SampleArtists(artists, cursor: 4, count: 3);
        Assert.Equal(new long[] { 5, 1, 2 }, sample.Select(artist => artist.Id).ToArray());
    }

    [Theory]
    [InlineData("2026-12-01", 2026, 12, 1)]
    [InlineData("2026", 2026, 1, 1)]
    public void ParseReleaseDateHandlesFullAndYearOnlyDates(string value, int year, int month, int day)
    {
        var parsed = DiscoverySpotlightService.ParseReleaseDate(value);
        Assert.NotNull(parsed);
        Assert.Equal(new DateTimeOffset(year, month, day, 0, 0, 0, TimeSpan.Zero), parsed);
    }

    [Fact]
    public void NormalizeKeyIgnoresCaseAndPunctuation()
    {
        Assert.Equal("thewall", DiscoverySpotlightService.NormalizeKey("The Wall!"));
        Assert.Equal("thewall", DiscoverySpotlightService.NormalizeKey("the-wall"));
    }

    private static MediaServerSoundtrackItemDto SoundtrackRow(
        string serverType,
        string libraryId,
        string category,
        string itemId,
        string title,
        string? imageUrl,
        string kind,
        string? deezerId,
        string matchTitle,
        string? matchUrl,
        string? coverUrl,
        bool isActive = true,
        int year = 2024,
        string? provider = null) => new()
        {
            ServerType = serverType,
            ServerLabel = serverType,
            LibraryId = libraryId,
            LibraryName = libraryId,
            Category = category,
            ItemId = itemId,
            Title = title,
            Year = year,
            ImageUrl = imageUrl,
            IsActive = isActive,
            FirstSeenUtc = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero),
            LastSeenUtc = new DateTimeOffset(2026, 12, 12, 0, 0, 0, TimeSpan.Zero),
            Soundtrack = new MediaServerSoundtrackMatchDto
            {
                Kind = kind,
                DeezerId = deezerId,
                Title = matchTitle,
                Subtitle = "Soundtrack",
                Url = matchUrl ?? string.Empty,
                CoverUrl = coverUrl,
                Score = 90,
                Provider = provider
            }
        };

    private static MediaServerSoundtrackSettings SoundtrackSettings(params (string Server, MediaServerSoundtrackLibrarySettings Library)[] libraries)
    {
        var settings = new MediaServerSoundtrackSettings();
        foreach (var (server, library) in libraries)
        {
            if (!settings.Servers.TryGetValue(server, out var serverSettings))
            {
                serverSettings = new MediaServerSoundtrackServerSettings();
                settings.Servers[server] = serverSettings;
            }

            serverSettings.Libraries[library.LibraryId] = library;
        }

        return settings;
    }

    private static MediaServerSoundtrackLibrarySettings SoundtrackLibrary(string id, bool enabled, bool ignored, bool seen, int seenDaysAgo = 0) => new()
    {
        LibraryId = id,
        Name = $"Library {id}",
        Category = MediaServerSoundtrackConstants.MovieCategory,
        Enabled = enabled,
        Ignored = ignored,
        LastSeenUtc = seen ? DateTimeOffset.UtcNow.AddDays(-seenDaysAgo) : null
    };

    private static PlatformAuthState ConnectedAuth() => new()
    {
        Plex = new PlexAuth { Url = "https://plex.local", Token = "token" },
        Jellyfin = new JellyfinAuth { Url = "https://jellyfin.local", ApiKey = "key" }
    };
}
