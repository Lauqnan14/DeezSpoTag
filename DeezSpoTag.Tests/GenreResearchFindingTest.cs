using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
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
/// Covers the audited Research finding text: it is shipped with the research
/// record, shown separately from the structured notes, and never accompanied by
/// source material. Findings are read-only.
/// </summary>
public sealed class GenreResearchFindingTest : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "genre-finding-" + Guid.NewGuid());

    public GenreResearchFindingTest() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

    private static string RepoFile(params string[] parts) => Path.Combine(
        new[] { AppContext.BaseDirectory, "..", "..", "..", ".." }.Concat(parts).ToArray());

    [Fact]
    public void ShippedCatalog_CarriesTheAuditedFindingOnEveryResearchRecord()
    {
        var researched = ResearchedGenreCatalog.Current.Terms
            .Where(term => term.Research is not null)
            .ToList();

        Assert.NotEmpty(researched);
        Assert.All(researched, term =>
            Assert.False(string.IsNullOrWhiteSpace(term.Research!.Finding),
                $"'{term.Id}' has research but no finding"));
    }

    [Fact]
    public void ShippedCatalog_HasNoSourceFields()
    {
        var json = File.ReadAllText(RepoFile(
            "DeezSpoTag.Services", "Genre", "Data", "genre-intelligence-taxonomy.json"));

        Assert.DoesNotContain("\"sources\"", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Independent Source", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sourceUrls", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TaxonomyPayload_ProjectsTheFindingButNoSources()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new System.Collections.Generic.Dictionary<string, string?>
            {
                ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(_directory, "library.db")
            })
            .Build();
        var store = new PersonalGenreStore(configuration);
        var service = new PersonalGenreService(
            store, null!, NullLogger<PersonalGenreService>.Instance);
        var controller = new PersonalGenreApiController(service);

        var payload = Assert.IsType<OkObjectResult>(
            await controller.GetTaxonomy(default, includeResearch: true));
        var json = JsonSerializer.SerializeToElement(
            payload.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var term = json.GetProperty("taxa").EnumerateArray()
            .Single(item => item.GetProperty("id").GetString() == "acousmatic");
        var research = term.GetProperty("research");

        Assert.Equal(JsonValueKind.String, research.GetProperty("finding").ValueKind);
        Assert.False(string.IsNullOrWhiteSpace(research.GetProperty("finding").GetString()));
        Assert.False(research.TryGetProperty("sources", out _));
    }

    [Fact]
    public void FindingsAreNotUserEditable()
    {
        Assert.DoesNotContain(
            typeof(PersonalGenreResearchEdit).GetProperties(),
            property => property.Name.Equals("Finding", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(
            typeof(PersonalGenreResearchEdit).GetProperties(),
            property => property.Name.Equals("Sources", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ShippedFindingsAreCleanSourceFreeStatements()
    {
        var findings = ResearchedGenreCatalog.Current.Terms
            .Where(term => term.Research is not null)
            .Select(term => term.Research!.Finding ?? string.Empty)
            .Where(text => text.Length > 0)
            .ToList();
        Assert.NotEmpty(findings);
        Assert.DoesNotContain(findings, text =>
            Regex.IsMatch(text, @"Wikipedia|AllMusic|https?://|Source tag:|corroborat|not counted|Propose |Retain existing",
                RegexOptions.IgnoreCase));

        var kapuka = Assert.Single(ResearchedGenreCatalog.Current.Terms, term => term.Id == "kapuka");
        Assert.Contains("studio", kapuka.Research!.Finding!, StringComparison.OrdinalIgnoreCase);
        var gengetone = Assert.Single(ResearchedGenreCatalog.Current.Terms, term => term.Id == "gengetone");
        Assert.Contains("era", gengetone.Research!.Finding!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RowEditor_ShowsFindingAsItsOwnDisclosureWithoutSources()
    {
        var script = File.ReadAllText(RepoFile(
            "DeezSpoTag.Web", "wwwroot", "js", "personal-genre.js"));
        var css = File.ReadAllText(RepoFile(
            "DeezSpoTag.Web", "wwwroot", "css", "autotag.css"));

        Assert.Contains("pg-associations-editor-grid", script, StringComparison.Ordinal);
        Assert.Contains("#autotag-genre-intelligence-panel .pg-associations-editor-grid", css, StringComparison.Ordinal);
        foreach (var field in new[] { "statuses", "labels", "eras", "regions", "places", "countries" })
        {
            Assert.Contains("'" + field + "'", script, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("research.finding", script, StringComparison.Ordinal);
        Assert.DoesNotContain("Edit associations", script, StringComparison.Ordinal);
        Assert.DoesNotContain("research.sources", script, StringComparison.Ordinal);
        Assert.DoesNotContain("pg-research-source", script, StringComparison.Ordinal);
    }
}
