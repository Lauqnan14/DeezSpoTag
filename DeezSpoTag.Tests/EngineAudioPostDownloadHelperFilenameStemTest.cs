using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Tidal;
using DeezSpoTag.Services.Download.Utils;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class EngineAudioPostDownloadHelperFilenameStemTest
{
    [Theory]
    [InlineData("stereo", "Album", 6, 12, "06")]
    [InlineData("atmos", "Album", 6, 12, "06")]
    [InlineData("stereo", "EP", 3, 5, "03")]
    [InlineData("atmos", "EP", 3, 5, "03")]
    [InlineData("stereo", "Single", 2, 2, "02")]
    [InlineData("atmos", "Single", 2, 2, "02")]
    public void EngineQueueSeed_ReloadsReleaseNumberInsteadOfQueuePosition(
        string contentType, string album, int number, int total, string prefix)
    {
        var request = new NumberedTrackRequest
        {
            Title = "Song", Artist = "Artist", Album = album, CollectionType = "album",
            Position = 37, TrackNumber = number, TrackTotal = total, DiscNumber = 2, DiscTotal = 2
        };
        var payload = new TidalQueueItem { TidalId = "123" };
        DeezSpoTag.Web.Controllers.Api.EngineDownloadControllerCommon.PopulateSharedQueueFields(
            payload, DeezSpoTag.Web.Controllers.Api.EngineDownloadControllerCommon.CreateQueueTrackSeed(request),
            "LOSSLESS", null, [], 0, contentType);
        var restored = System.Text.Json.JsonSerializer.Deserialize<TidalQueueItem>(
            System.Text.Json.JsonSerializer.Serialize(payload))!;
        var settings = CreateSettings();
        settings.TracknameTemplate = "%tracknumber% - %title%";
        var result = EngineAudioPostDownloadHelper.BuildTrackContext(restored, settings,
            new EnhancedPathTemplateProcessor(NullLogger<EnhancedPathTemplateProcessor>.Instance), "tidal", restored.TidalId);
        Assert.Equal($"{prefix} - Song", result.PathResult.Filename);
        Assert.Equal(number, result.Track.TrackNumber);
        Assert.Equal(total, result.Track.Album?.TrackTotal);
        Assert.Equal(2, result.Track.DiscNumber);
        Assert.Equal(2, result.Track.Album?.DiscTotal);
        Assert.Equal(37, result.Track.Position);
    }

    private sealed class NumberedTrackRequest : DeezSpoTag.Web.Controllers.Api.EngineDownloadTrackDtoBase;

    [Theory]
    [InlineData("stereo", 0)]
    [InlineData("atmos", 0)]
    [InlineData("stereo", 4)]
    [InlineData("atmos", 4)]
    public void RecommendationPositionCannotBecomeTheFilenameOrTagTrackNumber(string contentType, int albumNumber)
    {
        var settings = CreateSettings();
        settings.TracknameTemplate = "%tracknumber% - %title%";
        var processor = new EnhancedPathTemplateProcessor(NullLogger<EnhancedPathTemplateProcessor>.Instance);
        var payload = new TidalQueueItem { Title = "Song", Artist = "Artist", Album = "Album",
            CollectionType = "album", ContentType = contentType, Position = 37, TrackNumber = albumNumber };
        var context = EngineAudioPostDownloadHelper.BuildTrackContext(payload, settings, processor, "tidal", "123");
        Assert.Equal(albumNumber, context.Track.TrackNumber);
        Assert.DoesNotContain("37", context.PathResult.Filename);
        Assert.Equal(37, context.Track.Position);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public void FinalTagSynchronizationDoesNotInventAnAlbumNumber(int albumNumber)
    {
        var track = new DeezSpoTag.Core.Models.Track { TrackNumber = albumNumber };
        EngineAudioPostDownloadHelper.SynchronizeTrackWithPayloadForTagging(track,
            new TidalQueueItem { Position = 37, Title = "Song", Artist = "Artist", Album = "Album" });
        Assert.Equal(albumNumber, track.TrackNumber);
    }

    [Theory]
    [InlineData(false, 4)]
    [InlineData(true, 37)]
    public void ExplicitPlaylistCompilationNumberingRemainsAnIndependentUserSetting(bool compilation, int expected)
    {
        var settings = CreateSettings();
        settings.Tags.SavePlaylistAsCompilation = compilation;
        var payload = new TidalQueueItem { Title = "Song", Artist = "Artist", Album = "Album", TrackNumber = 4,
            Position = 37, CollectionType = "playlist", CollectionName = "User playlist" };
        var context = EngineAudioPostDownloadHelper.BuildTrackContext(payload, settings,
            new EnhancedPathTemplateProcessor(NullLogger<EnhancedPathTemplateProcessor>.Instance), "tidal", "123");
        Assert.Equal(expected, context.Track.TrackNumber);
    }

    [Fact]
    public void GeneratePaths_UsesTrackTemplateForAlbumDownloads()
    {
        var settings = CreateSettings();
        settings.TracknameTemplate = "%artist% - %title%";
        settings.AlbumTracknameTemplate = "%tracknumber% - %title%";

        var artist = new DeezSpoTag.Core.Models.Artist("Cardi B");
        var track = new DeezSpoTag.Core.Models.Track
        {
            Title = "I Like It",
            MainArtist = artist,
            TrackNumber = 1,
            Album = new DeezSpoTag.Core.Models.Album("Invasion of Privacy")
            {
                MainArtist = artist,
                TrackTotal = 13
            }
        };

        var processor = new EnhancedPathTemplateProcessor(NullLogger<EnhancedPathTemplateProcessor>.Instance);
        var result = processor.GeneratePaths(track, "album", settings);

        Assert.Equal("Cardi B - I Like It", result.Filename);
    }

    [Fact]
    public void GeneratePaths_DoesNotStackArtistPrefix_WhenTemplateIsReapplied()
    {
        var settings = CreateSettings();
        settings.TracknameTemplate = "%artist% - %title%";

        var artist = new DeezSpoTag.Core.Models.Artist("Cardi B");
        var track = new DeezSpoTag.Core.Models.Track
        {
            Title = "Cardi B - I Like It",
            MainArtist = artist,
            TrackNumber = 1,
            Album = new DeezSpoTag.Core.Models.Album("Invasion of Privacy")
            {
                MainArtist = artist,
                TrackTotal = 13
            }
        };

        var processor = new EnhancedPathTemplateProcessor(NullLogger<EnhancedPathTemplateProcessor>.Instance);
        var result = processor.GeneratePaths(track, "track", settings);

        Assert.Equal("Cardi B - I Like It", result.Filename);
    }

    [Fact]
    public void BuildTrackContext_DoesNotTrimDottedTitleAsFileExtension()
    {
        var settings = CreateSettings();
        var processor = new EnhancedPathTemplateProcessor(NullLogger<EnhancedPathTemplateProcessor>.Instance);
        var payload = new TidalQueueItem
        {
            CollectionType = "track",
            Title = "Mr. Brightside",
            Artist = "The Killers",
            Album = "Hot Fuss",
            TrackNumber = 1,
            Position = 1
        };

        var context = EngineAudioPostDownloadHelper.BuildTrackContext(
            payload,
            settings,
            processor,
            "tidal",
            payload.TidalId);

        Assert.Equal("literal:The Killers - Mr. Brightside", context.FilenameFormat);
    }

    [Fact]
    public void BuildTrackContext_DoesNotTrimFeaturedTokenAfterDot()
    {
        var settings = CreateSettings();
        settings.FeaturedToTitle = "2";
        var processor = new EnhancedPathTemplateProcessor(NullLogger<EnhancedPathTemplateProcessor>.Instance);
        var payload = new TidalQueueItem
        {
            CollectionType = "track",
            Title = "Dah! (feat. Alikiba)",
            Artist = "Nandy",
            Album = "Dah! (feat. Alikiba)",
            TrackNumber = 1,
            Position = 1
        };

        var context = EngineAudioPostDownloadHelper.BuildTrackContext(
            payload,
            settings,
            processor,
            "tidal",
            payload.TidalId);

        Assert.Equal("literal:Nandy - Dah! (feat. Alikiba)", context.FilenameFormat);
    }

    [Fact]
    public void BuildTrackContext_StripsTidalAtmosVersionFromAlbumFolderOnly()
    {
        var settings = CreateSettings();
        settings.DownloadLocation = "/downloads";
        settings.CreateAlbumFolder = true;
        settings.AlbumNameTemplate = "%album%";
        var processor = new EnhancedPathTemplateProcessor(NullLogger<EnhancedPathTemplateProcessor>.Instance);
        var payload = new TidalQueueItem
        {
            CollectionType = "album",
            Title = "break da law",
            Artist = "21 Savage",
            Album = "i am > i was (Dolby Atmos Version)",
            Quality = "DOLBY_ATMOS",
            TrackNumber = 2,
            Position = 2
        };

        var context = EngineAudioPostDownloadHelper.BuildTrackContext(
            payload,
            settings,
            processor,
            "tidal",
            payload.TidalId);

        Assert.Equal("/downloads/i am _ i was", context.PathResult.FilePath);
        Assert.Equal("i am > i was (Dolby Atmos Version)", context.Track.Album?.Title);
    }

    [Fact]
    public void BuildTrackContext_KeepsTidalStereoAlbumFolderAsProvided()
    {
        var settings = CreateSettings();
        settings.DownloadLocation = "/downloads";
        settings.CreateAlbumFolder = true;
        settings.AlbumNameTemplate = "%album%";
        var processor = new EnhancedPathTemplateProcessor(NullLogger<EnhancedPathTemplateProcessor>.Instance);
        var payload = new TidalQueueItem
        {
            CollectionType = "album",
            Title = "break da law",
            Artist = "21 Savage",
            Album = "i am > i was (Dolby Atmos Version)",
            Quality = "LOSSLESS",
            TrackNumber = 2,
            Position = 2
        };

        var context = EngineAudioPostDownloadHelper.BuildTrackContext(
            payload,
            settings,
            processor,
            "tidal",
            payload.TidalId);

        Assert.Equal("/downloads/i am _ i was (Dolby Atmos Version)", context.PathResult.FilePath);
        Assert.Equal("i am > i was (Dolby Atmos Version)", context.Track.Album?.Title);
    }

    [Fact]
    public void BuildTrackContext_MultiDiscRelease_KeepsDiscNumberAndLeavesUnknownDiscTotalUnset()
    {
        var settings = CreateSettings();
        settings.TracknameTemplate = "%tracknumber% - %title%";
        var processor = new EnhancedPathTemplateProcessor(NullLogger<EnhancedPathTemplateProcessor>.Instance);
        var payload = new TidalQueueItem { Title = "Song", Artist = "Artist", Album = "Album",
            CollectionType = "album", ContentType = "stereo", Position = 6, TrackNumber = 6,
            DiscNumber = 2, TrackTotal = 12, DiscTotal = 0 };
        var context = EngineAudioPostDownloadHelper.BuildTrackContext(payload, settings, processor, "tidal", "123");
        Assert.Equal(6, context.Track.TrackNumber);
        Assert.Equal(2, context.Track.DiscNumber);
        Assert.Equal(12, context.Track.Album?.TrackTotal);
        // A disc number must never masquerade as the disc total of its release.
        Assert.Null(context.Track.Album?.DiscTotal);
    }

    [Fact]
    public void BuildTrackContext_SelectedReleaseNumberWinsOverSpotifyNumber()
    {
        var settings = CreateSettings();
        settings.TracknameTemplate = "%tracknumber% - %title%";
        var processor = new EnhancedPathTemplateProcessor(NullLogger<EnhancedPathTemplateProcessor>.Instance);
        var payload = new TidalQueueItem { Title = "Song", Artist = "Artist", Album = "Album",
            CollectionType = "album", ContentType = "atmos", Position = 2, TrackNumber = 6,
            SpotifyTrackNumber = 2, DiscNumber = 2, SpotifyDiscNumber = 1, TrackTotal = 12,
            SpotifyTotalTracks = 9, DiscTotal = 2 };
        var context = EngineAudioPostDownloadHelper.BuildTrackContext(payload, settings, processor, "tidal", "123");
        Assert.Equal(6, context.Track.TrackNumber);
        Assert.Equal(2, context.Track.DiscNumber);
        Assert.Equal(12, context.Track.Album?.TrackTotal);
        Assert.Equal(2, context.Track.Album?.DiscTotal);
        Assert.StartsWith("06 - Song", context.PathResult.Filename);
    }

    private static DeezSpoTagSettings CreateSettings()
    {
        return new DeezSpoTagSettings
        {
            TracknameTemplate = "%artist% - %title%",
            AlbumNameTemplate = "%album%",
            CreatePlaylistFolder = false,
            CreateArtistFolder = false,
            CreateAlbumFolder = false,
            CreateSingleFolder = false,
            Tags = new TagSettings
            {
                SingleAlbumArtist = true,
                MultiArtistSeparator = "default"
            }
        };
    }
}
