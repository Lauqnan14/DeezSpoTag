using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Services.Genre;
using DeezSpoTag.Web.Controllers.Api;
using DeezSpoTag.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// The Associations notes are evidence for Style Construction. They must hold
/// clean label names and clean era labels with year ranges, not research prose.
/// </summary>
public sealed class GenreAssociationCleanupTest : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "genre-associations-" + Guid.NewGuid());

    public GenreAssociationCleanupTest() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    private PersonalGenreStore NewStore() => new(new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(_directory, "library.db")
        }).Build());

    [Fact]
    public void Cleaner_SplitsLabelsAndDropsCitationsAndLicensePhrases()
    {
        var labels = GenreAssociationCleaner.CleanLabels(
            "Kennis Music (Lagos, 1998); Mo'Hits Records (Lagos, mid-2000s) "
            + "(Wikipedia Afrobeats; Music In Africa)");
        Assert.Equal(new[] { "Kennis Music", "Mo'Hits Records" }, labels);

        Assert.Equal(
            new[] { "Slaughter Gang, LLC", "Epic Records" },
            GenreAssociationCleaner.CleanLabels("Slaughter Gang, LLC/Epic Records"));
        Assert.Equal(
            new[] { "Willy Paul", "ONErpm" },
            GenreAssociationCleaner.CleanLabels("Willy Paul,Under Exclusive License to ONErpm"));
        Assert.Equal(
            new[] { "pgLang", "Interscope Records" },
            GenreAssociationCleaner.CleanLabels("pgLang, under exclusive license to Interscope Records"));
    }

    [Fact]
    public void Cleaner_KeepsTheEraNameWithoutSourceNotes()
    {
        Assert.Equal("Late 1990s–2000s", GenreAssociationCleaner.CleanEraLabel(
            "Late 1990s–2000s (sound); term early 2010s (UK)"));
        Assert.Equal("2020s", GenreAssociationCleaner.CleanEraLabel(
            "2020s (The NATIVE 2025; OkayAfrica 2025)"));
        Assert.Equal(string.Empty, GenreAssociationCleaner.CleanEraLabel(null));
    }

    [Fact]
    public void CanonicalEraLabel_UsesTheRangeRatherThanTheWording()
    {
        var era = new ResearchEra("1990s onward (Wikipedia)", [new ResearchEraRange(1990, null)]);
        Assert.Equal("1990–present", GenreAssociationCleaner.CanonicalEraLabel(era));
        Assert.Equal("1997–2009", GenreAssociationCleaner.CanonicalEraLabel(
            new ResearchEra("late 1990s–present", [new ResearchEraRange(1997, 2009)])));
    }

    [Fact]
    public void ShippedCatalog_HasStructuredLabelsAndCleanEras()
    {
        var catalog = ResearchedGenreCatalog.Current;
        Assert.True(catalog.TryGetById("genge", out var genge));
        Assert.True(catalog.TryGetById("kapuka", out var kapuka));

        Assert.Equal(new[] { "Calif Records" }, genge.Research!.Labels);
        Assert.Equal(new[] { "Ogopa Deejays" }, kapuka.Research!.Labels);
        Assert.Equal("1997–2003", genge.Research.Era!.Label);
        Assert.Equal("1997–2009", kapuka.Research.Era!.Label);
        Assert.NotEmpty(kapuka.Research.Era.Ranges);

        Assert.All(catalog.Terms, term =>
        {
            foreach (var label in term.Research?.Labels ?? [])
            {
                Assert.DoesNotContain("(", label, StringComparison.Ordinal);
                Assert.DoesNotContain(";", label, StringComparison.Ordinal);
            }
            if (term.Research?.Era is { } era)
            {
                Assert.Single(era.Ranges);
                Assert.Matches(@"^-?\d+( BCE)?(–(present|-?\d+( BCE)?))?$", era.Label);
                Assert.Equal(era.Label, GenreAssociationCleaner.CanonicalEraLabel(era));
            }
        });
    }

    [Fact]
    public void WordOnlyAndMultiRangeEras_AreNumericSingleSpans()
    {
        var catalog = ResearchedGenreCatalog.Current;
        Assert.True(catalog.TryGetById("afro-cuban", out var colonial));
        Assert.True(catalog.TryGetById("gwo-ka", out var slavery));
        Assert.True(catalog.TryGetById("ancient-greek-music", out var greek));
        Assert.True(catalog.TryGetById("afropiano", out var multi));

        Assert.Equal("1492–1898", colonial.Research!.Era!.Label);
        Assert.Equal("1500–1848", slavery.Research!.Era!.Label);
        Assert.Equal("800 BCE–146 BCE", greek.Research!.Era!.Label);
        Assert.Equal("2017–2023", multi.Research!.Era!.Label);
        Assert.Single(multi.Research.Era!.Ranges);
    }

    [Fact]
    public void EraRanges_AreFoundFromTheCleanEraLabel()
    {
        var ranges = ResearchedGenreCatalog.EraRangesFor("1997–2009");
        Assert.NotEmpty(ranges);
        Assert.Contains(ranges, range => range.Contains(2005));
        Assert.Empty(ResearchedGenreCatalog.EraRangesFor("not a known era"));
    }

    [Fact]
    public void PickerOptions_OnlyOfferCleanValues()
    {
        var options = PersonalGenreOptions.Build(
            PersonalGenreCatalog.Default, null, null);

        Assert.Contains(options.Labels, option => option.Value == "Calif Records");
        Assert.Contains(options.Eras, option => option.Value == "1997–2009");
        Assert.DoesNotContain(options.Eras, option => option.Value == "Late 1990s–2000s");
        Assert.All(options.Labels, option =>
        {
            Assert.DoesNotContain("(", option.Value, StringComparison.Ordinal);
            Assert.DoesNotContain("Wikipedia", option.Value, StringComparison.Ordinal);
        });
        Assert.All(options.Eras, option =>
            Assert.Matches(@"^-?\d+( BCE)?(–(present|-?\d+( BCE)?))?$", option.Value));
        Assert.Equal(options.Eras.Count, options.Eras.Select(option => option.Value).Distinct(StringComparer.OrdinalIgnoreCase).Count());

        var eraValues = options.Eras.Select(option => option.Value).ToArray();
        static int Start(string value)
        {
            var match = Regex.Match(value, @"^(\d+)( BCE)?");
            if (!match.Success) return int.MinValue;
            var year = int.Parse(match.Groups[1].Value);
            return match.Groups[2].Success ? -year : year;
        }
        Assert.True(Start(eraValues[0]) >= Start(eraValues[1]));
        Assert.True(Start(eraValues[0]) > Start(eraValues[^1]));
        Assert.True(Start(eraValues[^1]) < 0);
        Assert.True(Array.IndexOf(eraValues, "1997–2009") < Array.IndexOf(eraValues, "500–800"));
        Assert.True(Array.IndexOf(eraValues, "500–800") < Array.IndexOf(eraValues, "800 BCE–146 BCE"));
    }

    [Fact]
    public void PlaceAndLabelOptions_ContainNoResearchNoise()
    {
        var options = PersonalGenreOptions.Build(PersonalGenreCatalog.Default, null, null);

        var places = options.Places.Select(option => option.Value).ToArray();
        Assert.DoesNotContain("1990s", places, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("13th-c", places, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("schmidt-2019", places, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(places, place =>
            Regex.IsMatch(place, @"\b(century|festival|series|accounts?|un-m49)\b", RegexOptions.IgnoreCase));

        var labels = options.Labels.Select(option => option.Value).ToArray();
        Assert.Contains("Crammed Discs", labels, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(labels, label =>
            Regex.IsMatch(label, @"\b(series|one source|defining label)\b", RegexOptions.IgnoreCase));
    }

    [Fact]
    public async Task LegacyProseEdits_AreProjectedAsCleanAssociations()
    {
        var store = NewStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(TermEdits:
        [
            new PersonalGenreTermEdit("kapuka", Research: new PersonalGenreResearchEdit(
                Status: "Verified",
                Label: "Ogopa Deejays (The Standard; Music In Africa)",
                Era: "Late 1990s–2000s (Standard)"))
        ]));

        var service = new PersonalGenreService(store, null!, NullLogger<PersonalGenreService>.Instance);
        var controller = new PersonalGenreApiController(service);
        var response = Assert.IsType<OkObjectResult>(
            await controller.GetTaxonomy(CancellationToken.None, includeResearch: true));
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(response.Value));
        var row = json.RootElement.GetProperty("taxa").EnumerateArray()
            .Single(item => item.GetProperty("Id").GetString() == "kapuka");
        var research = row.GetProperty("research");

        Assert.Equal("Ogopa Deejays", Assert.Single(
            research.GetProperty("Labels").EnumerateArray().Select(item => item.GetString())));
        Assert.Equal("1997–2009", research.GetProperty("Era").GetProperty("Label").GetString());
        Assert.NotEmpty(research.GetProperty("Era").GetProperty("Ranges").EnumerateArray());
    }

    [Fact]
    public void LegacyProseEdits_StillValidateAfterCleaning()
    {
        var edits = new[]
        {
            new PersonalGenreTermEdit("kapuka", Research: new PersonalGenreResearchEdit(
                Label: "Ogopa Deejays (The Standard; Music In Africa)",
                Era: "Late 1990s–2000s (Standard)"))
        };
        var options = PersonalGenreOptions.Build(PersonalGenreCatalog.Default, null, edits);
        Assert.Null(PersonalGenreOptions.FirstInvalidValue(edits, options));
    }

    [Fact]
    public async Task LinkedGeography_ProjectsLegacyValuesAndSavesOnlyExplicitAssociations()
    {
        var store = NewStore();
        var token = CancellationToken.None;
        await store.SaveSettingsAsync(new PersonalGenreSettings(TermEdits:
        [
            new("kenyan-pop", Research: new PersonalGenreResearchEdit(
                RegionTokens: ["east-african"], Countries: ["Kenya", "kenya"]))
        ]));
        var service = new PersonalGenreService(store, null!, NullLogger<PersonalGenreService>.Instance);
        var controller = new PersonalGenreApiController(service);

        var browse = Assert.IsType<OkObjectResult>(await controller.GetTaxonomy(token));
        var browseJson = JsonSerializer.SerializeToElement(browse.Value);
        Assert.Contains(browseJson.GetProperty("countries").EnumerateArray(),
            country => country.GetProperty("code").GetString() == "KE"
                       && country.GetProperty("slug").GetString() == "kenya");
        var browseRow = browseJson.GetProperty("taxa").EnumerateArray()
            .Single(item => item.GetProperty("Id").GetString() == "kenyan-pop");
        Assert.Equal("kenya", Assert.Single(browseRow.GetProperty("countryIds").EnumerateArray()).GetString());
        Assert.Equal(JsonValueKind.Null, browseRow.GetProperty("research").ValueKind);

        async Task<JsonElement> ReadResearch()
        {
            var response = Assert.IsType<OkObjectResult>(
                await controller.GetTaxonomy(token, includeResearch: true));
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(response.Value));
            return json.RootElement.GetProperty("taxa").EnumerateArray()
                .Single(item => item.GetProperty("Id").GetString() == "kenyan-pop")
                .GetProperty("research").Clone();
        }

        var options = Assert.IsType<GenrePickerOptions>(Assert.IsType<OkObjectResult>(
            await controller.GetVocabularyOptions(token)).Value);
        var eastAfrica = Assert.Single(options.Regions, option => option.Value == "east-africa");
        Assert.Equal("East Africa", eastAfrica.Label);
        Assert.Contains("uganda", eastAfrica.LinkedValues!);
        Assert.DoesNotContain(options.Regions, option => option.Value == "east-african");
        Assert.Contains("east-africa",
            Assert.Single(options.Countries, option => option.Value == "kenya").LinkedValues!);

        var legacy = await ReadResearch();
        Assert.Equal("east-africa", Assert.Single(legacy.GetProperty("RegionTokens").EnumerateArray()).GetString());
        Assert.Equal("kenya", Assert.Single(legacy.GetProperty("Countries").EnumerateArray())
            .GetProperty("slug").GetString());

        var request = new PersonalGenreSettingsRequest
        {
            TermEdits = [new("kenyan-pop", Research: new PersonalGenreResearchEdit(
                RegionTokens: ["east-africa", "africa"], Countries: ["kenya", "uganda"]))]
        };
        Assert.IsType<OkObjectResult>(await controller.UpdateSettings(request, token));
        var saved = await ReadResearch();
        Assert.Equal(new[] { "east-africa", "africa" },
            saved.GetProperty("RegionTokens").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal(new[] { "kenya", "uganda" },
            saved.GetProperty("Countries").EnumerateArray().Select(item => item.GetProperty("slug").GetString()));

        var clear = new PersonalGenreSettingsRequest
        {
            TermEdits = [new("kenyan-pop", Research: new PersonalGenreResearchEdit(
                RegionTokens: ["east-africa"], Countries: []))]
        };
        Assert.IsType<OkObjectResult>(await controller.UpdateSettings(clear, token));
        Assert.Empty((await ReadResearch()).GetProperty("Countries").EnumerateArray());

        var invalid = new PersonalGenreSettingsRequest
        {
            TermEdits = [new("kenyan-pop", Research: new PersonalGenreResearchEdit(Countries: ["east-africa"]))]
        };
        Assert.IsType<BadRequestObjectResult>(await controller.UpdateSettings(invalid, token));
        Assert.Empty((await ReadResearch()).GetProperty("Countries").EnumerateArray());
    }
}
