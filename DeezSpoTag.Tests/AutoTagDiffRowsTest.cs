using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using DeezSpoTag.Web.Services;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// The popup must present one row per logical field. Meta and raw tag frames are
/// two readings of the same file data; container-specific names (GENRE on FLAC,
/// TCON on MP3, ©gen on MP4) must not become second rows for the same change.
/// </summary>
public sealed class AutoTagDiffRowsTest
{
    [Fact]
    public void MergedRows_DoNotDuplicateGenreOrTitle()
    {
        var original = Snapshot(
            "Original",
            ["African Music"],
            new Dictionary<string, string[]>
            {
                ["TITLE"] = ["Original"],
                ["GENRE"] = ["African Music"]
            });
        var corrected = Snapshot(
            "Corrected",
            ["HipHop"],
            new Dictionary<string, string[]>
            {
                ["TITLE"] = ["Corrected"],
                ["GENRE"] = ["HipHop"]
            });
        var stored = Stored(original, corrected, Step("audiomack", original, corrected));

        var selected = Select(stored, "audiomack");

        Assert.Equal(["Title", "Genres"], selected.Rows.Select(row => row.Label));
        var title = Assert.Single(selected.Rows, row => row.Label == "Title");
        Assert.Equal("Original", title.Before);
        Assert.Equal("Corrected", title.After);
        var genres = Assert.Single(selected.Rows, row => row.Label == "Genres");
        Assert.Equal("African Music", genres.Before);
        Assert.Equal("HipHop", genres.After);
    }

    [Fact]
    public void ConflictingRawGenre_RemainsVisibleOnTheMergedRow()
    {
        var original = Snapshot(
            "Track",
            ["African Music"],
            new Dictionary<string, string[]> { ["GENRE"] = ["African Music"] });
        var corrected = Snapshot(
            "Track",
            ["HipHop"],
            new Dictionary<string, string[]> { ["GENRE"] = ["Pop"] });
        var stored = Stored(original, corrected, Step("audiomack", original, corrected));

        var selected = Select(stored, "audiomack");

        var genres = Assert.Single(selected.Rows, row => row.Label == "Genres");
        Assert.Equal("HipHop", genres.After);
        Assert.Equal("GENRE: Pop", genres.AfterDetail);
        Assert.DoesNotContain(selected.Rows, row => row.Label == "Tag: GENRE");
    }

    [Fact]
    public void ItunesTrackId_SameIdUnderDifferentKeys_ProducesNoRow()
    {
        var before = Snapshot(
            "Track",
            tags: new Dictionary<string, string[]> { ["APPLE_TRACK_ID"] = ["1751342660"] });
        var after = Snapshot(
            "Track",
            tags: new Dictionary<string, string[]> { ["ITUNES_TRACK_ID"] = ["1751342660"] });
        var stored = Stored(before, after, Step("itunes", before, after));

        var selected = Select(stored, "itunes");

        Assert.Empty(selected.Rows);
    }

    [Fact]
    public void ItunesTrackId_ChangedId_ProducesOneCanonicalRow()
    {
        var before = Snapshot(
            "Track",
            tags: new Dictionary<string, string[]> { ["APPLE_TRACK_ID"] = ["1751342660"] });
        var after = Snapshot(
            "Track",
            tags: new Dictionary<string, string[]> { ["ITUNES_TRACK_ID"] = ["1751342766"] });
        var stored = Stored(before, after, Step("itunes", before, after));

        var selected = Select(stored, "itunes");

        var row = Assert.Single(selected.Rows);
        Assert.Equal("iTunes Track ID", row.Label);
        Assert.Equal("1751342660", row.Before);
        Assert.Equal("1751342766", row.After);
    }

    [Fact]
    public void ItunesTrackId_ConflictingAliases_RemainVisibleOnOneRow()
    {
        var before = Snapshot(
            "Track",
            tags: new Dictionary<string, string[]>
            {
                ["APPLE_TRACK_ID"] = ["111"],
                ["ITUNES_TRACK_ID"] = ["222"]
            });
        var after = Snapshot(
            "Track",
            tags: new Dictionary<string, string[]> { ["ITUNES_TRACK_ID"] = ["222"] });
        var stored = Stored(before, after, Step("itunes", before, after));

        var selected = Select(stored, "itunes");

        var row = Assert.Single(selected.Rows);
        Assert.Equal("iTunes Track ID", row.Label);
        Assert.Equal("222, 111", row.Before);
        Assert.Equal("222", row.After);
        Assert.Equal("APPLE_TRACK_ID: 111", row.BeforeDetail);
    }

    [Fact]
    public void ItunesTrackId_NamespacedMp4Alias_MergesWithBareAlias()
    {
        var before = Snapshot(
            "Track",
            tags: new Dictionary<string, string[]> { ["APPLE_TRACK_ID"] = ["1751342660"] });
        var after = Snapshot(
            "Track",
            tags: new Dictionary<string, string[]> { ["iTunes:ITUNES_TRACK_ID"] = ["1751342660"] });
        var stored = Stored(before, after, Step("itunes", before, after));

        var selected = Select(stored, "itunes");

        Assert.Empty(selected.Rows);
    }

    [Fact]
    public void ItunesTrackId_ExtraValueUnderOneKey_IsVisible()
    {
        var before = Snapshot(
            "Track",
            tags: new Dictionary<string, string[]> { ["ITUNES_TRACK_ID"] = ["111"] });
        var after = Snapshot(
            "Track",
            tags: new Dictionary<string, string[]> { ["ITUNES_TRACK_ID"] = ["111", "222"] });
        var stored = Stored(before, after, Step("itunes", before, after));

        var selected = Select(stored, "itunes");

        var row = Assert.Single(selected.Rows);
        Assert.Equal("111", row.Before);
        Assert.Equal("111, 222", row.After);
    }

    [Fact]
    public void ItunesTrackId_SameIdInTwoAliasesThenOne_ProducesNoRow()
    {
        var before = Snapshot(
            "Track",
            tags: new Dictionary<string, string[]>
            {
                ["APPLE_TRACK_ID"] = ["1751342660"],
                ["ITUNES_TRACK_ID"] = ["1751342660"]
            });
        var after = Snapshot(
            "Track",
            tags: new Dictionary<string, string[]> { ["ITUNES_TRACK_ID"] = ["1751342660"] });
        var stored = Stored(before, after, Step("itunes", before, after));

        var selected = Select(stored, "itunes");

        Assert.Empty(selected.Rows);
    }

    [Fact]
    public void CumulativeRows_MissingBeforeSnapshot_AreEmpty()
    {
        var current = Snapshot(
            "Track",
            tags: new Dictionary<string, string[]> { ["GENRE"] = ["Dance"] });
        var stored = new AutoTagTagDiff
        {
            Path = "/music/track.flac",
            Before = null,
            After = current,
            LastPlatform = "audiomack"
        };

        var selected = Select(stored, null!);

        Assert.Empty(selected.Rows);
    }

    [Fact]
    public void StageRows_ShowMoodStyleSeparationHiddenByTheCumulativeComparison()
    {
        var original = Snapshot(
            "Track",
            tags: new Dictionary<string, string[]>
            {
                ["STYLE"] = ["Amapiano"],
                ["MOOD"] = ["Happy"]
            });
        var provider = Snapshot(
            "Track",
            tags: new Dictionary<string, string[]>
            {
                ["STYLE"] = ["Amapiano", "Happy"],
                ["MOOD"] = ["Sad"]
            });
        var cleaned = Snapshot(
            "Track",
            tags: new Dictionary<string, string[]>
            {
                ["STYLE"] = ["Amapiano"],
                ["MOOD"] = ["Happy"]
            });
        var stored = Stored(
            original,
            cleaned,
            Step("audiomack", original, provider),
            Step("genre-intelligence", provider, cleaned));

        var selected = Select(stored, "genre-intelligence");

        Assert.DoesNotContain(selected.Rows, row => row.Label is "Style" or "Mood");
        Assert.True(selected.StageAvailable);
        Assert.Equal("genre-intelligence", selected.StagePlatform);
        var style = Assert.Single(selected.StageRows, row => row.Label == "Style");
        Assert.Equal("Amapiano, Happy", style.Before);
        Assert.Equal("Amapiano", style.After);
        var mood = Assert.Single(selected.StageRows, row => row.Label == "Mood");
        Assert.Equal("Sad", mood.Before);
        Assert.Equal("Happy", mood.After);
    }

    [Fact]
    public void StageRows_ShowCaseOnlyMoodCorrection()
    {
        var before = Snapshot(
            "Track",
            tags: new Dictionary<string, string[]> { ["MOOD"] = ["happy"] });
        var after = Snapshot(
            "Track",
            tags: new Dictionary<string, string[]> { ["MOOD"] = ["Happy"] });
        var stored = Stored(before, after, Step("genre-intelligence", before, after));

        var selected = Select(stored, "genre-intelligence");

        var mood = Assert.Single(selected.StageRows, row => row.Label == "Mood");
        Assert.Equal("happy", mood.Before);
        Assert.Equal("Happy", mood.After);
    }

    [Fact]
    public void StageRows_MissingBeforeSnapshot_IsUnavailableWithoutSubstitution()
    {
        var original = Snapshot(
            "Track",
            tags: new Dictionary<string, string[]> { ["GENRE"] = ["Dance"] });
        var after = Snapshot(
            "Track",
            tags: new Dictionary<string, string[]> { ["GENRE"] = ["Dance"], ["MOOD"] = ["Happy"] });
        // The step recorded only its after snapshot; substituting the run's
        // original snapshot would attribute this change to the wrong stage.
        var stored = Stored(original, after, new AutoTagPlatformDiffSnapshot
        {
            Platform = "audiomack",
            Status = "tagged",
            Before = null,
            After = after
        });

        var selected = Select(stored, "audiomack");

        Assert.True(selected.StageAvailable == false);
        Assert.Equal("audiomack", selected.StagePlatform);
        Assert.Empty(selected.StageRows);
    }

    [Fact]
    public void CumulativeRows_MissingAfterSnapshot_AreEmpty()
    {
        var original = Snapshot(
            "Track",
            tags: new Dictionary<string, string[]> { ["GENRE"] = ["Dance"] });
        var stored = new AutoTagTagDiff
        {
            Path = "/music/track.flac",
            Before = original,
            After = null,
            LastPlatform = "finalization"
        };

        var selected = Select(stored, null!);

        Assert.Empty(selected.Rows);
    }

    [Fact]
    public void Year_SameYearDifferentFullDate_StaysVisibleOnOneRow()
    {
        var before = Snapshot(
            "Track",
            genres: null,
            tags: new Dictionary<string, string[]> { ["DATE"] = ["2024-01-01"] });
        before.Meta = new QuickTagDumpMeta { Title = "Track", Year = 2024 };
        var after = Snapshot(
            "Track",
            genres: null,
            tags: new Dictionary<string, string[]> { ["DATE"] = ["2024-06-15"] });
        after.Meta = new QuickTagDumpMeta { Title = "Track", Year = 2024 };
        var stored = Stored(before, after, Step("discogs", before, after));

        var selected = Select(stored, "discogs");

        var year = Assert.Single(selected.Rows, row => row.Label == "Year");
        Assert.Equal("DATE: 2024-01-01", year.BeforeDetail);
        Assert.Equal("DATE: 2024-06-15", year.AfterDetail);
        Assert.DoesNotContain(selected.Rows, row => row.Label == "Tag: DATE");
    }

    [Fact]
    public void TrackPosition_RenumberKeepsOneMergedRowWithoutRawDuplicate()
    {
        var before = Snapshot(
            "Track",
            tags: new Dictionary<string, string[]> { ["TRACKNUMBER"] = ["3/10"] });
        before.Meta = new QuickTagDumpMeta { Title = "Track", TrackNumber = 3, TrackTotal = 10 };
        var after = Snapshot(
            "Track",
            tags: new Dictionary<string, string[]> { ["TRACKNUMBER"] = ["4/10"] });
        after.Meta = new QuickTagDumpMeta { Title = "Track", TrackNumber = 4, TrackTotal = 10 };
        var stored = Stored(before, after, Step("discogs", before, after));

        var selected = Select(stored, "discogs");

        Assert.Equal(["Track #"], selected.Rows.Select(row => row.Label));
        Assert.Equal("3", Assert.Single(selected.Rows).Before);
        Assert.Equal("4", Assert.Single(selected.Rows).After);
    }

    private static AutoTagTagDiff Select(AutoTagTagDiff stored, string platform)
        => (AutoTagTagDiff)typeof(AutoTagService)
            .GetMethod("SelectRequestedPlatformDiff", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [stored, platform])!;

    private static AutoTagTagDiff Stored(
        AutoTagTagSnapshot before,
        AutoTagTagSnapshot after,
        params AutoTagPlatformDiffSnapshot[] steps)
        => new()
        {
            Path = "/music/track.flac",
            Before = before,
            After = after,
            LastPlatform = steps[^1].Platform,
            PlatformDiffs = steps.ToList()
        };

    private static AutoTagPlatformDiffSnapshot Step(
        string platform,
        AutoTagTagSnapshot before,
        AutoTagTagSnapshot after)
        => new()
        {
            Platform = platform,
            Status = "tagged",
            Before = before,
            After = after
        };

    private static AutoTagTagSnapshot Snapshot(
        string title = "",
        string[]? genres = null,
        Dictionary<string, string[]>? tags = null)
    {
        return new AutoTagTagSnapshot
        {
            Meta = new QuickTagDumpMeta
            {
                Title = title,
                Genres = genres?.ToList() ?? []
            },
            Tags = (tags ?? new Dictionary<string, string[]>())
                .ToDictionary(
                    entry => entry.Key,
                    entry => entry.Value.ToList(),
                    StringComparer.OrdinalIgnoreCase)
        };
    }
}
