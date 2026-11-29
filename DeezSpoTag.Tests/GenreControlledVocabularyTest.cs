using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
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
/// Covers the closed vocabularies the vocabulary row editor selects from, and
/// the server-side guard that a saved edit may only reference known values.
/// </summary>
public sealed class GenreControlledVocabularyTest : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "genre-vocab-" + Guid.NewGuid());

    public GenreControlledVocabularyTest() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    private IConfiguration Configuration()
        => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(_directory, "library.db")
            })
            .Build();

    private PersonalGenreStore NewStore() => new(Configuration());

    private PersonalGenreService NewService() => new(
        NewStore(), null!, NullLogger<PersonalGenreService>.Instance);

    private static GenrePickerOptions Options(
        PersonalGenreControlledVocabulary? user = null,
        IReadOnlyList<PersonalGenreTermEdit>? edits = null)
        => PersonalGenreOptions.Build(PersonalGenreCatalog.Default, user, edits);

    // ---------------------------------------------------------------- the option lists

    [Fact]
    public void ParentOptions_AreExistingGenreOrStyleTerms()
    {
        var options = Options();

        Assert.Contains(options.Parents, option => option.Value == "hip-hop");
        Assert.All(options.Parents, option =>
            Assert.True(option.Kind is "genre" or "style", $"'{option.Value}' is not a musical parent"));
        Assert.DoesNotContain(options.Parents, option => option.Kind == "context");
    }

    [Fact]
    public void AliasAndGeoOptions_ComeFromTheAppCatalogs()
    {
        var options = Options();

        // A shipped alias and a shipped researched place/country.
        Assert.Contains(options.Aliases, option => option.Value == "Boomba");
        Assert.Contains(options.Labels, option => !string.IsNullOrWhiteSpace(option.Value));
        Assert.Contains(options.Eras, option => !string.IsNullOrWhiteSpace(option.Value));
        // East Africa is a shipped geo place, not one of the browsing regions.
        Assert.Contains(options.Places, option => option.Value == "east-africa");
        Assert.Contains(options.Places, option => !string.IsNullOrWhiteSpace(option.Value));
        Assert.Contains(options.Countries, option => !string.IsNullOrWhiteSpace(option.Value));
        Assert.Equal(4, options.Statuses.Count);
    }

    [Fact]
    public void UserCreatedValues_ExtendTheClosedLists()
    {
        var user = new PersonalGenreControlledVocabulary(
            Labels: [new("my-label", "My Label")],
            Eras: [new("my-era", "My Era")],
            Regions: [new("my-region", "My Region")],
            Places: [new("my-place", "My Place")],
            Countries: [new("my-country", "My Country")]);

        var options = Options(user);

        Assert.Contains(options.Labels, option => option.Value == "My Label");
        Assert.Contains(options.Eras, option => option.Value == "My Era");
        Assert.Contains(options.Regions, option => option.Value == "My Region");
        Assert.Contains(options.Places, option => option.Value == "my-place" && option.Label == "My Place");
        Assert.Contains(options.Countries, option => option.Value == "my-country" && option.Label == "My Country");
    }

    // ---------------------------------------------------------------- validation

    [Fact]
    public void Validation_RejectsValuesTheAppDoesNotKnow()
    {
        var edits = new[]
        {
            new PersonalGenreTermEdit(
                "hip-hop",
                ParentIds: ["not-a-term"],
                Aliases: ["not-a-known-alias"],
                Research: new PersonalGenreResearchEdit(Label: "Not a known label"))
        };

        var invalid = PersonalGenreOptions.FirstInvalidValue(edits, Options());

        Assert.NotNull(invalid);
        Assert.Contains("not in the taxonomy", invalid, StringComparison.Ordinal);
    }

    [Fact]
    public void Validation_AcceptsKnownAndUserCreatedValues()
    {
        var user = new PersonalGenreControlledVocabulary(
            Regions: [new("my-region", "My Region")]);
        var options = Options(user);
        var edits = new[]
        {
            new PersonalGenreTermEdit(
                "hip-hop",
                ParentIds: ["rock"],
                Aliases: ["Boomba"],
                Research: new PersonalGenreResearchEdit(
                    Status: "Verified", RegionTokens: ["My Region"]))
        };

        Assert.Null(PersonalGenreOptions.FirstInvalidValue(edits, options));
    }

    [Fact]
    public void ShippedPlaceAndCountryNames_RemainAllowed()
    {
        var edits = new[]
        {
            new PersonalGenreTermEdit("kapuka", Research: new PersonalGenreResearchEdit(
                Labels: ["Ogopa Deejays"], Era: "1997–2009",
                Places: ["Nairobi", "South B"], Countries: ["Kenya"]))
        };

        Assert.Null(PersonalGenreOptions.FirstInvalidValue(edits, Options(edits: edits)));
    }

    [Fact]
    public void ValuesAlreadyInSavedEdits_RemainAllowed()
    {
        var edits = new[]
        {
            new PersonalGenreTermEdit("hip-hop", Research: new PersonalGenreResearchEdit(Label: "Legacy label"))
        };

        Assert.Null(PersonalGenreOptions.FirstInvalidValue(edits, Options(edits: edits)));
    }

    // ---------------------------------------------------------------- store and API

    [Fact]
    public async Task ControlledVocabulary_RoundTripsThroughTheStore()
    {
        var store = NewStore();
        var user = new PersonalGenreControlledVocabulary(
            Regions: [new("my-region", "My Region")],
            Countries: [new("my-country", "My Country")]);

        await store.SaveSettingsAsync(new PersonalGenreSettings(ControlledVocabulary: user));
        var stored = await NewStore().GetSettingsAsync();

        Assert.NotNull(stored.ControlledVocabulary);
        Assert.Contains(stored.ControlledVocabulary!.Regions!, option => option.Name == "My Region");
        Assert.Contains(stored.ControlledVocabulary!.Countries!, option => option.Name == "My Country");
    }

    [Fact]
    public async Task AddingAnOption_MakesItSelectableAndSurvivesOtherSettingsSaves()
    {
        var service = NewService();
        var controller = new PersonalGenreApiController(service);

        var added = Assert.IsType<OkObjectResult>(await controller.AddVocabularyOption(
            new PersonalGenreVocabularyOptionRequest
            {
                Kind = "region", Slug = "custom-research-region", Name = "Custom Research Region"
            }, default));
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var json = JsonSerializer.SerializeToElement(added.Value, web);
        Assert.Contains(json.GetProperty("regions").EnumerateArray(),
            item => item.GetProperty("label").GetString() == "Custom Research Region");

        // A later settings save must not wipe the user's vocabulary.
        await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            MaxGenres = 5
        }, default);
        var options = JsonSerializer.SerializeToElement(
            Assert.IsType<OkObjectResult>(await controller.GetVocabularyOptions(default)).Value, web);
        Assert.Contains(options.GetProperty("regions").EnumerateArray(),
            item => item.GetProperty("value").GetString() == "Custom Research Region");
    }

    [Fact]
    public async Task SettingsSave_RejectsAnUnknownParent()
    {
        var controller = new PersonalGenreApiController(NewService());

        var result = await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            TermEdits = [new PersonalGenreTermEdit("hip-hop", ParentIds: ["not-a-term"])]
        }, default);

        var bad = Assert.IsType<BadRequestObjectResult>(result);
        var json = JsonSerializer.SerializeToElement(bad.Value);
        Assert.Contains("not in the taxonomy", json.GetProperty("error").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SettingsSave_RejectsAnUnknownResearchValue()
    {
        var controller = new PersonalGenreApiController(NewService());

        var result = await controller.UpdateSettings(new PersonalGenreSettingsRequest
        {
            TermEdits = [new PersonalGenreTermEdit(
                "hip-hop",
                Research: new PersonalGenreResearchEdit(Label: "Made up on the spot"))]
        }, default);

        var bad = Assert.IsType<BadRequestObjectResult>(result);
        var json = JsonSerializer.SerializeToElement(bad.Value);
        Assert.Contains("Add it first", json.GetProperty("error").GetString(), StringComparison.Ordinal);
    }
}
