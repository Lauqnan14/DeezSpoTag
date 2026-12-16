using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using DeezSpoTag.Core.Models.Deezer;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Web.Services;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
///     Approved design P1–P5: the daily visible selection excludes recordings, albums and
///     artists exposed in the retention window, keeps one track per artist and per album, only
///     falls back with explicit reason codes, rejects candidates without playable Deezer media,
///     and the weekly sections prefer Deezer-mapped songs with the same artist variety.
/// </summary>
public sealed class RecommendationVarietyTest
{
    private static RecommendationTrackDto Track(string id, string artistId, string artistName, string albumId, string albumTitle,
        string isrc = "", string? deezerId = null, string? seedArtistId = null)
        => new(id, $"Title {id}", 180, isrc, 0,
            new RecommendationArtistDto(artistId, artistName),
            new RecommendationAlbumDto(albumId, albumTitle, ""),
            RecommendationOrigin: "deezer", DeezerId: deezerId, SeedArtistId: seedArtistId);

    private static LibraryRecommendationService.DailyRecencyContext RecencyWith(HashSet<string>? tracks = null, HashSet<string>? albums = null, HashSet<string>? artists = null)
        => new(tracks ?? new HashSet<string>(StringComparer.Ordinal),
            albums ?? new HashSet<string>(StringComparer.Ordinal),
            artists ?? new HashSet<string>(StringComparer.Ordinal));

    // ---------------------------------------------------------------- P1: recency exclusion

    [Fact]
    public void RecentlyExposedTrackIsExcludedWhileFreshSupplyFillsQuota()
    {
        var recent = Track("1", "100", "Artist A", "200", "Album A");
        var fresh1 = Track("2", "101", "Artist B", "201", "Album B");
        var fresh2 = Track("3", "102", "Artist C", "202", "Album C");
        var recency = RecencyWith(tracks: new HashSet<string>(StringComparer.Ordinal) { "1" });
        var result = LibraryRecommendationService.BuildSavedDailySelection(
            new[] { recent, fresh1, fresh2 }, new Dictionary<string, int> { ["deezer"] = 2 }, 2,
            new DateOnly(2026, 12, 16), null, null, recency: recency, artistCap: 1, albumCap: 1);
        Assert.Equal(new[] { "2", "3" }, result.Select(t => t.Id).Order().ToArray());
        Assert.DoesNotContain(result, t => t.Id == "1");
    }

    [Fact]
    public void RecentlyExposedAlbumAndArtistExcludeSiblingTracks()
    {
        // The exposed album re-enters through a different recording, and the exposed artist
        // through another song: both must be treated as recent, not only the same track id.
        var siblingAlbum = Track("5", "105", "Artist E", "200", "Album A");
        var siblingArtist = Track("6", "100", "Artist A", "203", "Album D");
        var fresh = Track("7", "106", "Artist F", "204", "Album F");
        var recency = RecencyWith(albums: new HashSet<string>(StringComparer.Ordinal) { "album:200" },
            artists: new HashSet<string>(StringComparer.Ordinal) { "artist:100" });
        var result = LibraryRecommendationService.BuildSavedDailySelection(
            new[] { siblingAlbum, siblingArtist, fresh }, new Dictionary<string, int> { ["deezer"] = 1 }, 1,
            new DateOnly(2026, 12, 16), null, null, recency: recency, artistCap: 1, albumCap: 1);
        var track = Assert.Single(result);
        Assert.Equal("7", track.Id);
    }

    [Fact]
    public void RecentExposureFallsBackWithReasonWhenFreshSupplyIsShort()
    {
        var recent = Track("1", "100", "Artist A", "200", "Album A");
        var fresh = Track("2", "101", "Artist B", "201", "Album B");
        var recency = RecencyWith(tracks: new HashSet<string>(StringComparer.Ordinal) { "1" });
        var reasons = new List<string>();
        var result = LibraryRecommendationService.BuildSavedDailySelection(
            new[] { recent, fresh }, new Dictionary<string, int> { ["deezer"] = 2 }, 2,
            new DateOnly(2026, 12, 16), null, null, recency: recency, artistCap: 1, albumCap: 1,
            fallbackReasons: reasons);
        Assert.Equal(2, result.Count);
        Assert.Contains("recent_exposure_fallback", reasons);
    }

    [Fact]
    public void FreshSecondSongIsPreferredOverRecentlyExposedDistinctArtist()
    {
        var first = Track("1", "100", "Artist A", "200", "Album A");
        var second = Track("2", "100", "Artist A", "201", "Album B");
        var recent = Track("3", "101", "Artist B", "202", "Album C");
        var reasons = new List<string>();
        var selected = LibraryRecommendationService.BuildSavedDailySelection(
            new[] { first, second, recent }, new Dictionary<string, int> { ["deezer"] = 2 }, 2,
            new DateOnly(2026, 12, 16), null, null,
            recency: RecencyWith(tracks: new HashSet<string>(StringComparer.Ordinal) { "3" }),
            artistCap: 1, albumCap: 1, fallbackReasons: reasons);
        Assert.Equal(new[] { "1", "2" }, selected.Select(track => track.Id).Order().ToArray());
        Assert.DoesNotContain("recent_exposure_fallback", reasons);
        Assert.Contains("artist_repeat_fallback", reasons);
    }

    [Fact]
    public void OldExposurePayloadsWithoutKeysDoNotSuppressAnything()
    {
        // Entries written before the variety work have null album/artist keys; they must keep
        // suppressing only their own recording.
        var sameTrack = Track("1", "100", "Artist A", "200", "Album A");
        var sibling = Track("5", "105", "Artist E", "200", "Album A");
        var fresh = Track("7", "106", "Artist F", "204", "Album F");
        var recency = RecencyWith(tracks: new HashSet<string>(StringComparer.Ordinal) { "1" });
        var result = LibraryRecommendationService.BuildSavedDailySelection(
            new[] { sameTrack, sibling, fresh }, new Dictionary<string, int> { ["deezer"] = 2 }, 2,
            new DateOnly(2026, 12, 16), null, null, recency: recency, artistCap: 1, albumCap: 1);
        // Without album keys the album sibling stays eligible; only the exposed recording is gone.
        Assert.Equal(new[] { "5", "7" }, result.Select(t => t.Id).Order().ToArray());
    }

    [Fact]
    public void IsRecentlyExposedChecksTrackAlbumAndArtistKeys()
    {
        var recency = RecencyWith(
            tracks: new HashSet<string>(StringComparer.Ordinal) { "9" },
            albums: new HashSet<string>(StringComparer.Ordinal) { "album:200" },
            artists: new HashSet<string>(StringComparer.Ordinal) { "artist:100" });
        Assert.True(LibraryRecommendationService.IsRecentlyExposed(Track("9", "1", "A", "1", "B"), recency));
        Assert.True(LibraryRecommendationService.IsRecentlyExposed(Track("8", "1", "A", "200", "B"), recency));
        Assert.True(LibraryRecommendationService.IsRecentlyExposed(Track("8", "100", "A", "1", "B"), recency));
        Assert.False(LibraryRecommendationService.IsRecentlyExposed(Track("8", "101", "A", "201", "B"), recency));
        Assert.False(LibraryRecommendationService.IsRecentlyExposed(Track("8", "101", "A", "201", "B"), null));
    }

    // ------------------------------------------------- P2/P3: artist-unique and album-unique selection

    [Fact]
    public void VisibleSelectionHoldsOneTrackPerArtist()
    {
        var tracks = new[]
        {
            Track("1", "100", "Artist A", "200", "Album A"),
            Track("2", "100", "Artist A", "201", "Album B"),
            Track("3", "101", "Artist B", "202", "Album C"),
            Track("4", "102", "Artist C", "203", "Album D")
        };
        var result = LibraryRecommendationService.BuildSavedDailySelection(
            tracks, new Dictionary<string, int> { ["deezer"] = 3 }, 3, new DateOnly(2026, 12, 16),
            null, null, artistCap: 1, albumCap: 1);
        Assert.Equal(3, result.Count);
        Assert.Equal(3, result.Select(t => t.Artist.Id).Distinct().Count());
        Assert.Equal(3, result.Select(t => t.Album.Id).Distinct().Count());
    }

    [Fact]
    public void VisibleSelectionHoldsOneTrackPerAlbum()
    {
        // Two different artists sharing one album (compilation/featuring) must not both appear.
        var tracks = new[]
        {
            Track("1", "100", "Artist A", "200", "Album A"),
            Track("2", "101", "Artist B", "200", "Album A"),
            Track("3", "102", "Artist C", "202", "Album C")
        };
        var result = LibraryRecommendationService.BuildSavedDailySelection(
            tracks, new Dictionary<string, int> { ["deezer"] = 2 }, 2, new DateOnly(2026, 12, 16),
            null, null, artistCap: 1, albumCap: 1);
        Assert.Equal(2, result.Count);
        Assert.Equal(2, result.Select(t => t.Album.Id).Distinct().Count());
    }

    [Fact]
    public void ArtistCapFallsBackWithReasonWhenSupplyIsShort()
    {
        var tracks = new[]
        {
            Track("1", "100", "Artist A", "200", "Album A"),
            Track("2", "100", "Artist A", "201", "Album B")
        };
        var reasons = new List<string>();
        var result = LibraryRecommendationService.BuildSavedDailySelection(
            tracks, new Dictionary<string, int> { ["deezer"] = 2 }, 2, new DateOnly(2026, 12, 16),
            null, null, artistCap: 1, albumCap: 1, fallbackReasons: reasons);
        Assert.Equal(2, result.Count);
        Assert.Contains("artist_repeat_fallback", reasons);
        Assert.DoesNotContain("album_repeat_fallback", reasons);
    }

    [Fact]
    public void AlbumCapFallsBackWithReasonWhenSupplyIsShort()
    {
        var tracks = new[]
        {
            Track("1", "100", "Artist A", "200", "Album A"),
            Track("2", "101", "Artist B", "200", "Album A")
        };
        var reasons = new List<string>();
        var result = LibraryRecommendationService.BuildSavedDailySelection(
            tracks, new Dictionary<string, int> { ["deezer"] = 2 }, 2, new DateOnly(2026, 12, 16),
            null, null, artistCap: 1, albumCap: 1, fallbackReasons: reasons);
        Assert.Equal(2, result.Count);
        Assert.Contains("album_repeat_fallback", reasons);
        Assert.DoesNotContain("artist_repeat_fallback", reasons);
    }

    [Fact]
    public void DefaultSelectionStaysUnconstrained()
    {
        // The raw pool build and existing callers rely on the unconstrained default: a
        // single-artist candidate set must still fill the whole quota.
        var tracks = Enumerable.Range(1, 4).Select(n => Track(n.ToString(), "100", "Artist A", "200", "Album A")).ToList();
        var result = LibraryRecommendationService.BuildSavedDailySelection(
            tracks, new Dictionary<string, int> { ["deezer"] = 4 }, 4, new DateOnly(2026, 12, 16), null, null);
        Assert.Equal(4, result.Count);
        Assert.True(LibraryRecommendationService.HasCompleteDailyAllocation(result, new Dictionary<string, int> { ["deezer"] = 4 }));
    }

    // ---------------------------------------------------------------- P4: playability gate

    [Fact]
    public void UnplayableGatewayTracksAreNotPlayable()
    {
        Assert.False(LibraryRecommendationService.EvaluateRecommendationPlayability(new GwTrack()));
        Assert.False(LibraryRecommendationService.EvaluateRecommendationPlayability(null));
    }

    [Fact]
    public void PlayableGatewayTracksAreRecognizedByEverySignal()
    {
        Assert.True(LibraryRecommendationService.EvaluateRecommendationPlayability(new GwTrack { FilesizeMp3128 = 1000 }));
        Assert.True(LibraryRecommendationService.EvaluateRecommendationPlayability(new GwTrack { FilesizeMp3320 = 1000 }));
        Assert.True(LibraryRecommendationService.EvaluateRecommendationPlayability(new GwTrack { FilesizeFlac = 1000 }));
        Assert.True(LibraryRecommendationService.EvaluateRecommendationPlayability(new GwTrack { MediaVersion = 5 }));
        Assert.True(LibraryRecommendationService.EvaluateRecommendationPlayability(new GwTrack { Md5Origin = "abc123" }));
        // The sentinel "0" means "not encoded"; it must not read as playable on its own.
        Assert.False(LibraryRecommendationService.EvaluateRecommendationPlayability(new GwTrack { Md5Origin = "0" }));
    }

    [Fact]
    public void PlaybackEvidenceDistinguishesContextFromMediaSignals()
    {
        Assert.Equal(LibraryRecommendationService.RecommendationPlaybackEvidence.Unavailable,
            LibraryRecommendationService.EvaluateRecommendationPlaybackEvidence(new GwTrack()));
        Assert.Equal(LibraryRecommendationService.RecommendationPlaybackEvidence.MediaIndicated,
            LibraryRecommendationService.EvaluateRecommendationPlaybackEvidence(new GwTrack { TrackToken = "token" }));
        Assert.Equal(LibraryRecommendationService.RecommendationPlaybackEvidence.MediaIndicated,
            LibraryRecommendationService.EvaluateRecommendationPlaybackEvidence(new GwTrack { TrackToken = "token", Md5Origin = "abc" }));
        Assert.Equal(LibraryRecommendationService.RecommendationPlaybackEvidence.PlaybackContext,
            LibraryRecommendationService.EvaluateRecommendationPlaybackEvidence(new GwTrack { TrackToken = "token", Md5Origin = "abc", MediaVersion = 7 }));
        Assert.Equal(LibraryRecommendationService.RecommendationPlaybackEvidence.MediaIndicated,
            LibraryRecommendationService.EvaluateRecommendationPlaybackEvidence(new GwTrack { FilesizeMp3128 = 10 }));
    }

    // ---------------------------------------------------------------- P5: seed probe scaling

    [Theory]
    [InlineData(500, 32)]
    [InlineData(6400, 32)]
    [InlineData(10_000, 50)]
    [InlineData(20_000, 100)]
    [InlineData(60_000, 128)]
    public void SeedProbeLimitScalesWithLibraryAndStaysBounded(int librarySize, int expected)
    {
        Assert.Equal(expected, LibraryRecommendationService.GetDailySeedProbeLimit(librarySize));
    }

    // ---------------------------------------------------------------- P4: weekly mapped-first visibility

    [Fact]
    public void FourteenDayRotationExhaustsFreshSupplyBeforeRepeating()
    {
        // 60 artists/albums supply 20 tracks per day for exactly three days fresh; from day 4
        // the retention window forces repeats and the reasons must state the actual repeats.
        var pool = Enumerable.Range(1, 60).Select(n => Track(n.ToString(), (100 + n).ToString(), "Artist " + n,
            (200 + n).ToString(), "Album " + n)).ToList();
        var day = new DateOnly(2026, 12, 1);
        var history = new List<(DateOnly Day, IReadOnlyList<RecommendationTrackDto> Selection)>();
        var repeatsByDay = new List<(DateOnly Day, int TrackRepeats, int ArtistRepeats, List<string> Reasons)>();
        for (var offset = 0; offset < 14; offset++)
        {
            var currentDay = day.AddDays(offset);
            var trackIds = new HashSet<string>(StringComparer.Ordinal);
            var albumKeys = new HashSet<string>(StringComparer.Ordinal);
            var artistKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (exposedDay, selection) in history)
            {
                if ((currentDay.ToDateTime(TimeOnly.MinValue) - exposedDay.ToDateTime(TimeOnly.MinValue)).Days > 14) continue;
                foreach (var track in selection)
                {
                    trackIds.Add(track.Id);
                    albumKeys.Add("album:" + track.Album.Id);
                    artistKeys.Add("artist:" + track.Artist.Id);
                }
            }
            var recency = trackIds.Count == 0 ? null : new LibraryRecommendationService.DailyRecencyContext(trackIds, albumKeys, artistKeys);
            var reasons = new List<string>();
            var selected = LibraryRecommendationService.BuildSavedDailySelection(
                pool, new Dictionary<string, int> { ["deezer"] = 20 }, 20, currentDay, null, null,
                recency: recency, artistCap: 1, albumCap: 1, fallbackReasons: reasons);
            var artistRepeats = selected.GroupBy(t => t.Artist.Id).Count(group => group.Count() > 1);
            var albumRepeats = selected.GroupBy(t => t.Album.Id).Count(group => group.Count() > 1);
            repeatsByDay.Add((currentDay, artistRepeats, albumRepeats, reasons));
            history.Add((currentDay, selected));

            // One song per artist/album always holds here: 60 unique albums/artists cover 20 slots.
            Assert.Equal(0, artistRepeats);
            Assert.Equal(0, albumRepeats);
            Assert.Equal(20, selected.Count);
        }

        // Days 1–3 are fully fresh; from day 4 the 14-day window forces recent reuse and the
        // diagnostics must say exactly that (not a blanket artist/album fallback).
        Assert.Equal(0, repeatsByDay[0].Reasons.Count);
        Assert.Equal(0, repeatsByDay[1].Reasons.Count);
        Assert.Equal(0, repeatsByDay[2].Reasons.Count);
        Assert.All(repeatsByDay.Skip(3), entry =>
            Assert.Contains("recent_exposure_fallback", entry.Reasons));
        // No artist/album fallback reason may appear while one-per-artist stays satisfied.
        Assert.All(repeatsByDay, entry =>
        {
            Assert.DoesNotContain("artist_repeat_fallback", entry.Reasons);
            Assert.DoesNotContain("album_repeat_fallback", entry.Reasons);
        });
    }

    [Fact]
    public void WeeklyVisibleOrderPrefersMappedTracksAndPreservesRelativeOrder()
    {
        var unmapped1 = Track("1", "100", "A", "200", "B");
        var mapped = Track("2", "101", "C", "201", "D", deezerId: "555");
        var unmapped2 = Track("3", "102", "E", "202", "F");
        var ordered = LibraryRecommendationService.OrderWeeklyVisibleTracksByMapping(new[] { unmapped1, mapped, unmapped2 });
        Assert.Equal(new[] { "2", "1", "3" }, ordered.Select(t => t.Id).ToArray());
        Assert.Equal(Enumerable.Range(1, 3), ordered.Select(t => t.TrackPosition));
    }

    // ---------------------------------------------------------------- P2: weekly artist variety

    private static IReadOnlyList<RecommendationTrackDto> InvokeSelectWeeklyArtistTracks(
        IReadOnlyList<RecommendationTrackDto> candidates, int limit, DateOnly weekStart, string sectionKey)
    {
        var method = typeof(LibraryRecommendationService).GetMethod("SelectWeeklyArtistTracks", BindingFlags.NonPublic | BindingFlags.Static)!;
        return (IReadOnlyList<RecommendationTrackDto>)method.Invoke(null, [candidates, limit, weekStart, sectionKey])!;
    }

    [Fact]
    public void WeeklySelectionPrefersDistinctArtistsAcrossSeedLanes()
    {
        // Two seed lanes both surface artist X; one per artist is preferred while supply lasts.
        var tracks = new[]
        {
            Track("1", "100", "Artist X", "200", "Album A", seedArtistId: "seedA"),
            Track("2", "100", "Artist X", "201", "Album B", seedArtistId: "seedB"),
            Track("3", "101", "Artist Y", "202", "Album C", seedArtistId: "seedA"),
            Track("4", "102", "Artist Z", "203", "Album D", seedArtistId: "seedB")
        };
        var result = InvokeSelectWeeklyArtistTracks(tracks, 3, new DateOnly(2026, 12, 14), "weekly-similar-artists");
        Assert.True(result.Count >= 3);
        Assert.Equal(result.Count, result.Select(t => t.Artist.Id).Distinct().Count());
    }

    [Fact]
    public void WeeklySelectionFillsTheSectionThroughRelaxedArtistRounds()
    {
        // Only one actual artist exists: round 1 takes one song, later rounds raise the
        // allowance until the section is filled instead of returning a short selection.
        var tracks = Enumerable.Range(1, 4).Select(n =>
            Track(n.ToString(), "100", "Artist X", (200 + n).ToString(), $"Album {n}", seedArtistId: $"seed{n % 2}")).ToList();
        var result = InvokeSelectWeeklyArtistTracks(tracks, 4, new DateOnly(2026, 12, 14), "weekly-missing-favourites");
        Assert.Equal(4, result.Count);
        Assert.Equal(4, result.Select(t => t.Id).Distinct().Count());
    }
}
