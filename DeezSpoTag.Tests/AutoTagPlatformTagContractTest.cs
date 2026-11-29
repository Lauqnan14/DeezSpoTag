using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using DeezSpoTag.Web.Services;
using DeezSpoTag.Web.Services.AutoTag;
using Xunit;

namespace DeezSpoTag.Tests;

public sealed class AutoTagPlatformTagContractTest
{
    [Fact]
    public void ResolveRequestedTags_PrefersTagsThenGapFillTags()
    {
        var withTags = JsonNode.Parse("""{"tags":["genre","key"],"gapFillTags":["label"]}""")!.AsObject();
        var gapOnly = JsonNode.Parse("""{"gapFillTags":["label","bpm"]}""")!.AsObject();

        Assert.Equal(new[] { "genre", "key" }, AutoTagPlatformTagContract.ResolveRequestedTags(withTags));
        Assert.Equal(new[] { "label", "bpm" }, AutoTagPlatformTagContract.ResolveRequestedTags(gapOnly));
    }

    [Fact]
    public void FilterOfferedTags_UsesUnionOfAllWriterPlatforms()
    {
        var supported = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["deezer"] = new(StringComparer.OrdinalIgnoreCase) { "genre", "label" },
            ["shazam"] = new(StringComparer.OrdinalIgnoreCase) { "genre", "key", "composer" }
        };

        var offered = AutoTagPlatformTagContract.FilterOfferedTags(
            ["genre", "key", "composer", "mood"],
            ["deezer", "shazam"],
            supported,
            static tag => tag?.Trim());

        Assert.Equal(new[] { "genre", "key", "composer" }, offered);
    }

    [Fact]
    public void EnrichmentAndEnhancement_KeepTheSameWriterPlatformsAfterFingerprint()
    {
        var enrichment = File.ReadAllText(Path.Join(FindRepoRoot(), "DeezSpoTag.Web", "Services", "AutoTagService.EnrichmentStages.cs"));
        var enhancement = PartialSourceReader.ReadTypeSource("DeezSpoTag.Web", "Services", "AutoTagService.cs");

        Assert.Contains("AutoTagPlatformTagContract.ResolveRequestedTags(baseRoot)", enrichment, StringComparison.Ordinal);
        Assert.Contains("ResolveEnhancementRequestedTags(baseRoot)", enhancement, StringComparison.Ordinal);
        Assert.DoesNotContain(
            "Where(platform => !string.Equals(platform, ShazamPlatformId",
            enrichment,
            StringComparison.Ordinal);
        Assert.Contains("includeConflictResolution: true", enhancement, StringComparison.Ordinal);
        Assert.Contains("includeSkipTagged: true", enhancement, StringComparison.Ordinal);
    }

    [Fact]
    public void ForcedFingerprint_DoesNotRemoveShazamAsAWriter()
    {
        var source = File.ReadAllText(Path.Join(FindRepoRoot(), "DeezSpoTag.Web", "Services", "AutoTagService.EnrichmentStages.cs"));
        Assert.Contains("Platforms = plan.Platforms.ToList()", source, StringComparison.Ordinal);
        Assert.Contains("ConfigureShazamFingerprintBootstrap(stageRoot)", source, StringComparison.Ordinal);
        var enhancement = PartialSourceReader.ReadTypeSource("DeezSpoTag.Web", "Services", "AutoTagService.cs");
        Assert.Contains("ConfigureShazamFingerprintBootstrap(stageRoot)", enhancement, StringComparison.Ordinal);
        Assert.DoesNotContain("enrichmentPlatforms.Add(ShazamPlatformId)", source, StringComparison.Ordinal);
    }

    [Fact]
    public void SharedIdentityModels_SerializeEveryInheritedContractAndRoundTripDefaults()
    {
        AssertIdentityContract<AutoTagTrack>();
        AssertIdentityContract<MusicBrainzTrack>();
    }

    [Fact]
    public void SharedIdentityModels_PinLegacyDefaultsAfterInheritanceExtraction()
    {
        var autoTag = new AutoTagTrack();
        Assert.Equal(string.Empty, autoTag.Title);
        Assert.Empty(autoTag.Artists);
        Assert.Empty(autoTag.AlbumArtists);
        Assert.Null(autoTag.Album);
        Assert.Null(autoTag.TrackId);
        Assert.Empty(autoTag.ArtistIds);
        Assert.Empty(autoTag.Media);
        Assert.Null(autoTag.TrackNumber);
        Assert.Null(autoTag.DiscNumber);
        Assert.Null(autoTag.Isrc);
        Assert.Empty(autoTag.Genres);
        Assert.Null(autoTag.ReleaseDate);
        Assert.Null(autoTag.Danceability);
        Assert.Null(autoTag.Energy);
        Assert.Null(autoTag.Tempo);
        Assert.Null(autoTag.Duration);
        Assert.Empty(autoTag.Styles);
        Assert.Empty(autoTag.Other);
        Assert.Empty(autoTag.RawTagsToRemove);

        var musicBrainz = new MusicBrainzTrack();
        Assert.Equal(string.Empty, musicBrainz.Title);
        Assert.Empty(musicBrainz.Artists);
        Assert.Equal(string.Empty, musicBrainz.Id);
        Assert.Equal(0, musicBrainz.Position);
        Assert.Null(musicBrainz.Number);
        Assert.Null(musicBrainz.Length);
        Assert.Equal("musicbrainz", musicBrainz.Platform);
        Assert.Equal(string.Empty, musicBrainz.Url);
        Assert.Equal(string.Empty, musicBrainz.ReleaseId);
        Assert.Equal(TimeSpan.Zero, musicBrainz.Duration);
        Assert.Null(musicBrainz.ReleaseYear);
        Assert.Empty(musicBrainz.RecordingGenres);
        Assert.Empty(musicBrainz.Other);
        Assert.Null(musicBrainz.Danceability);
        Assert.Null(musicBrainz.Tempo);
    }

    [Fact]
    public void AutoTagTrack_LegacyPopulatedJsonRoundTripsWithoutLoss()
    {
        const string legacy = """
            {
              "Title":"Song","Artists":["Artist"],"AlbumArtists":["Album Artist"],"Album":"Album",
              "TrackId":"provider-track","RecordingId":"recording","ArtistId":"artist","ArtistIds":["artist"],
              "AlbumArtistId":"album-artist","AlbumArtistIds":["album-artist"],"MediumTrackId":"medium-track",
              "ReleaseGroupId":"release-group","AlbumId":"album","ReleaseStatus":"Official","ReleaseCountry":"US",
              "Barcode":"012345678901","Media":["CD"],"TrackNumber":3,"TrackTotal":12,"ReleaseType":"Album",
              "DiscNumber":1,"DiscTotal":2,"Isrc":"USABC1234567","Isrcs":["USABC1234567"],"Label":"Label",
              "Labels":["Label"],"CatalogNumber":"CAT-1","CatalogNumbers":["CAT-1"],"Lyricist":"Writer",
              "Genres":["Pop"],"Art":"https://example.test/art.jpg","Remixers":["Remixer"],
              "ReleaseDate":"2024-02-03T00:00:00","Danceability":0.7,"Energy":0.8,"Tempo":123.5,
              "Url":"https://example.test/track","ReleaseId":"release","Publisher":"Publisher",
              "Styles":["Pop"],"Bpm":123,"Key":"C","Version":"","Mood":"Happy","Explicit":false,
              "Other":{"custom":["value"]},"RawTagsToRemove":["old"]
            }
            """;

        var track = JsonSerializer.Deserialize<AutoTagTrack>(legacy)!;
        var restored = JsonSerializer.Deserialize<AutoTagTrack>(JsonSerializer.Serialize(track))!;

        Assert.Equal("Song", restored.Title);
        Assert.Equal(new[] { "Artist" }, restored.Artists);
        Assert.Equal("provider-track", restored.TrackId);
        Assert.Equal("recording", restored.RecordingId);
        Assert.Equal("medium-track", restored.MediumTrackId);
        Assert.Equal("release-group", restored.ReleaseGroupId);
        Assert.Equal(3, restored.TrackNumber);
        Assert.Equal(12, restored.TrackTotal);
        Assert.Equal(1, restored.DiscNumber);
        Assert.Equal(2, restored.DiscTotal);
        Assert.Equal("USABC1234567", restored.Isrc);
        Assert.Equal(new[] { "USABC1234567" }, restored.Isrcs);
        Assert.Equal("CAT-1", restored.CatalogNumber);
        Assert.Equal(new[] { "Pop" }, restored.Genres);
        Assert.Equal(new DateTime(2024, 2, 3), restored.ReleaseDate);
        Assert.Equal(0.7, restored.Danceability);
        Assert.Equal(0.8, restored.Energy);
        Assert.Equal(123.5, restored.Tempo);
        Assert.Equal("https://example.test/track", restored.Url);
        Assert.Equal("release", restored.ReleaseId);
        Assert.Equal(new[] { "Pop" }, restored.Styles);
        Assert.Equal(123L, restored.Bpm);
        Assert.Equal("C", restored.Key);
        Assert.Equal("Happy", restored.Mood);
        Assert.False(restored.Explicit);
        Assert.Equal(new[] { "value" }, restored.Other["custom"]);
        Assert.Equal(new[] { "old" }, restored.RawTagsToRemove);
    }

    [Fact]
    public void MusicBrainzTrack_LegacyPopulatedJsonRoundTripsWithoutLoss()
    {
        const string legacy = """
            {
              "Title":"Song","Artists":["Artist"],"AlbumArtists":["Album Artist"],"Album":"Album",
              "TrackId":"provider-track","RecordingId":"recording","ArtistId":"artist","ArtistIds":["artist"],
              "AlbumArtistId":"album-artist","AlbumArtistIds":["album-artist"],"MediumTrackId":"medium-track",
              "ReleaseGroupId":"release-group","AlbumId":"album","ReleaseStatus":"Official","ReleaseCountry":"US",
              "Barcode":"012345678901","Media":["CD"],"TrackNumber":3,"TrackTotal":12,"ReleaseType":"Album",
              "DiscNumber":1,"DiscTotal":2,"Isrc":"USABC1234567","Isrcs":["USABC1234567"],"Label":"Label",
              "Labels":["Label"],"CatalogNumber":"CAT-1","CatalogNumbers":["CAT-1"],"Lyricist":"Writer",
              "Genres":["Pop"],"Art":"https://example.test/art.jpg","Remixers":["Remixer"],
              "ReleaseDate":"2024-02-03T00:00:00","Danceability":0.7,"Energy":0.8,"Tempo":123.5,
              "Id":"mb-track","Position":3,"Number":"A3","Length":180000,"Platform":"musicbrainz",
              "Url":"https://musicbrainz.org/recording/mb-track","ReleaseId":"mb-release","Duration":"00:03:00",
              "ReleaseYear":2024,"RecordingGenres":["Pop"]
            }
            """;

        var track = JsonSerializer.Deserialize<MusicBrainzTrack>(legacy)!;
        var restored = JsonSerializer.Deserialize<MusicBrainzTrack>(JsonSerializer.Serialize(track))!;

        Assert.Equal("Song", restored.Title);
        Assert.Equal("provider-track", restored.TrackId);
        Assert.Equal("recording", restored.RecordingId);
        Assert.Equal("medium-track", restored.MediumTrackId);
        Assert.Equal(3, restored.TrackNumber);
        Assert.Equal(1, restored.DiscNumber);
        Assert.Equal("USABC1234567", restored.Isrc);
        Assert.Equal("CAT-1", restored.CatalogNumber);
        Assert.Equal(new[] { "Pop" }, restored.Genres);
        Assert.Equal(0.7, restored.Danceability);
        Assert.Equal(123.5, restored.Tempo);
        Assert.Equal("mb-track", restored.Id);
        Assert.Equal(3, restored.Position);
        Assert.Equal("A3", restored.Number);
        Assert.Equal(180000, restored.Length);
        Assert.Equal("musicbrainz", restored.Platform);
        Assert.Equal("mb-release", restored.ReleaseId);
        Assert.Equal(TimeSpan.FromMinutes(3), restored.Duration);
        Assert.Equal(2024, restored.ReleaseYear);
        Assert.Equal(new[] { "Pop" }, restored.RecordingGenres);
    }

    private static void AssertIdentityContract<T>() where T : new()
    {
        var original = new T();
        var json = JsonSerializer.Serialize(original);
        using var document = JsonDocument.Parse(json);
        var contractProperties = typeof(T).GetProperties()
            .Concat(typeof(AutoTagTrackIdentityBase).GetProperties())
            .Concat(typeof(Core.Models.AudioFeaturesBase).GetProperties())
            .Where(property => property.GetMethod?.IsPublic == true && property.SetMethod?.IsPublic == true)
            .Select(property => property.Name)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        Assert.NotEmpty(contractProperties);
        Assert.All(contractProperties, propertyName =>
        {
            var property = typeof(T).GetProperty(propertyName)!;
            var jsonName = property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? propertyName;
            Assert.True(document.RootElement.TryGetProperty(jsonName, out _),
                $"{typeof(T).Name} serialization omitted inherited/shared property '{propertyName}' (JSON '{jsonName}').");
        });

        var restored = JsonSerializer.Deserialize<T>(json)!;
        Assert.Equal(json, JsonSerializer.Serialize(restored));
        Assert.NotNull(restored);
    }

    private static string FindRepoRoot()
    {
        var directory = AppContext.BaseDirectory;
        while (!string.IsNullOrWhiteSpace(directory))
        {
            if (File.Exists(Path.Join(directory, "DeezSpoTag.Web", "DeezSpoTag.Web.csproj")))
            {
                return directory;
            }

            directory = Directory.GetParent(directory)?.FullName ?? string.Empty;
        }

        throw new InvalidOperationException("Repository root not found.");
    }
}
