using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DeezSpoTag.Core.Utils;
using DeezSpoTag.Services.Genre;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Web.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DeezSpoTag.Tests;

/// <summary>
/// The one-time repair of stored Normalized Tags and Flagged Tags that still hold
/// whole comma-joined lists. Both lists and the migration marker commit together,
/// a failed backup or write leaves the prior lists intact, and reruns are no-ops.
/// </summary>
public sealed class GenreCommaListMigrationTest : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "genre-comma-repair-" + Guid.NewGuid());

    public GenreCommaListMigrationTest() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
        GC.SuppressFinalize(this);
    }

    private IConfiguration Configuration(string name = "library.db")
        => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Library"] = "Data Source=" + Path.Combine(_directory, name)
        }).Build();

    private PersonalGenreStore CreateStore(string name = "library.db") => new(Configuration(name));

    private static GenreNormalizationProvider CreateProvider(PersonalGenreStore store)
        => new(store, NullLogger<GenreNormalizationProvider>.Instance);

    private PersonalGenreService CreateService(
        PersonalGenreStore store,
        GenreNormalizationProvider? provider = null,
        Action? beforeCommitFailure = null,
        Func<PersonalGenreStore.WriteScope, CancellationToken, Task>? beforeRepairSave = null)
        => new(store,
            new LibraryRepository(Configuration(), NullLogger<LibraryRepository>.Instance),
            NullLogger<PersonalGenreService>.Instance,
            normalizationProvider: provider,
            beforeCommitFailure: beforeCommitFailure,
            beforeRepairSave: beforeRepairSave);

    private static PersonalGenreCompositeProposal Unknown(
        string raw,
        IEnumerable<string>? fields = null,
        string status = "pending",
        int occurrences = 1,
        IEnumerable<string>? sourceValues = null,
        IEnumerable<PersonalGenreComponentDecision>? componentDecisions = null)
        => new(
            PersonalGenreCompositeProposal.UnknownKind + ":" + GenreTagAliasNormalizer.ToLookupKey(raw),
            raw,
            [],
            occurrences,
            fields?.ToArray(),
            Status: status,
            SourceValues: sourceValues?.ToArray(),
            Kind: PersonalGenreCompositeProposal.UnknownKind,
            ComponentDecisions: componentDecisions?.ToArray());

    private static string Key(string value) => GenreTagAliasNormalizer.ToLookupKey(value);

    private static async Task<long> MarkerCountAsync(PersonalGenreStore store, string name)
    {
        await using var connection = new SqliteConnection("Data Source=" + store.GetDatabasePath());
        await connection.OpenAsync();
        await using var command = new SqliteCommand(
            "SELECT COUNT(*) FROM personal_genre_migration WHERE name = @name;", connection);
        command.Parameters.AddWithValue("name", name);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task<JsonDocument> ReadMarkerDetailAsync(PersonalGenreStore store)
    {
        var detail = await store.GetMigrationDetailAsync(PersonalGenreService.CommaListRepairMigrationName);
        Assert.False(string.IsNullOrWhiteSpace(detail));
        return JsonDocument.Parse(detail!);
    }

    [Fact]
    public async Task RepairsBothLists_PreservesDecisionsAndUnrelatedSettings_AndBacksUpFirst()
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            NormalizeGenreTags: true,
            AutoSplitKnownTags: true,
            TermEdits: [new PersonalGenreTermEdit("hip-hop", OriginalName: "HipHop")],
            GenreTagAliasRules: [new PersonalGenreAliasRule("My Alias", "Soul")],
            GenreTagBlockList: ["Blocked Thing"],
            Consolidations: [new PersonalGenreConsolidation("Rap", "hip-hop", "HipHop")],
            SplitRules:
            [
                // The two reported giant-list shapes: an all-known list and a
                // list with a known/unknown child.
                new PersonalGenreSplitRule("Electronic, House, Techno, Soul", ["Electronic", "House", "Techno", "Soul"]),
                new PersonalGenreSplitRule("House, Mystery, Techno", ["House", "Techno"]),
                // A comma inside an actual name survives decoding.
                new PersonalGenreSplitRule("Folk, World, & Country, Rock", ["Folk", "Rock"]),
                // A genuine composite inside a list still obeys Auto-Split.
                new PersonalGenreSplitRule("Soul/Funk, House", ["Soul", "Funk"]),
                // Explicit keep and disabled rules are preferences, not defects.
                new PersonalGenreSplitRule("My Kept List, House", [], KeepCombined: true),
                new PersonalGenreSplitRule("My Disabled List, Soul", ["Soul"], Enabled: false)
            ]));
        await store.UpsertCompositeProposalAsync(Unknown(
            "House, Mystery, Techno", fields: ["Genre", "Style"]));
        await store.UpsertCompositeProposalAsync(Unknown(
            "House, Existing Child, Kept Child, Accepted Child, Blocked Child, Fresh Unknown",
            fields: ["Genre"]));
        await store.UpsertCompositeProposalAsync(Unknown("Existing Child", status: "ignored"));
        await store.UpsertCompositeProposalAsync(Unknown("Kept Child", status: "kept"));
        await store.UpsertCompositeProposalAsync(Unknown("Accepted Child", status: "accepted"));
        await store.UpsertCompositeProposalAsync(Unknown("Blocked Child", status: "blocked"));
        await store.UpsertDecisionAsync(new PersonalGenreDecision(
            0, "Mystery Decision", "house", Priority: 1000, Origin: "rule"));
        await store.SaveSettingsAsync((await store.GetSettingsAsync()) with
        {
            SplitRules = (await store.GetSettingsAsync()).SplitRules!
                .Append(new PersonalGenreSplitRule("House, Mystery Decision", ["House"]))
                .ToArray()
        });

        var before = await store.GetSettingsAsync();
        var service = CreateService(store, CreateProvider(store));

        await service.RepairCommaJoinedListsAsync();

        var after = await store.GetSettingsAsync();
        Assert.True(await store.HasMigrationAsync(PersonalGenreService.CommaListRepairMigrationName));
        // Complete settings objects are equal apart from the repaired rule list.
        Assert.Equal(
            JsonSerializer.Serialize(before with { SplitRules = after.SplitRules }),
            JsonSerializer.Serialize(after));

        var rules = after.SplitRules ?? [];
        Assert.DoesNotContain(rules, rule => Key(rule.SourceValue) == Key("Electronic, House, Techno, Soul"));
        Assert.DoesNotContain(rules, rule => Key(rule.SourceValue) == Key("House, Mystery, Techno"));
        Assert.DoesNotContain(rules, rule => Key(rule.SourceValue) == Key("Folk, World, & Country, Rock"));
        Assert.DoesNotContain(rules, rule => Key(rule.SourceValue) == Key("Soul/Funk, House"));
        Assert.Contains(rules, rule => rule.SourceValue == "My Kept List, House" && rule.KeepCombined);
        Assert.Contains(rules, rule => rule.SourceValue == "My Disabled List, Soul" && !rule.Enabled);
        // The genuine composite owns its own rule; the list never becomes one.
        var composite = Assert.Single(rules.Where(rule => rule.SourceValue == "Soul/Funk"));
        Assert.Equal(["Soul", "Funk"], composite.Parts);
        Assert.DoesNotContain(rules, rule => rule.SourceValue.Contains(',', StringComparison.Ordinal)
            && rule.SourceValue != "My Kept List, House"
            && rule.SourceValue != "My Disabled List, Soul");

        var pending = await store.GetCompositeProposalsAsync("pending");
        Assert.Contains(pending, item => item.RawValue == "Mystery");
        Assert.Contains(pending, item => item.RawValue == "Fresh Unknown");
        // The literal comma name was never torn apart.
        Assert.DoesNotContain(pending, item => item.RawValue is "Folk" or "World" or "& Country");
        // Existing decisions keep their status; no child is re-flagged.
        Assert.DoesNotContain(pending, item => item.RawValue is "Existing Child" or "Kept Child"
            or "Accepted Child" or "Blocked Child" or "Mystery Decision");
        Assert.Single(await store.GetCompositeProposalsAsync("pending"), item => item.RawValue == "Mystery");
        // Two parents sharing a child do not multiply its occurrences.
        Assert.Equal(1, pending.Single(item => item.RawValue == "Mystery").Occurrences);
        Assert.Equal("ignored", (await store.GetCompositeProposalsAsync("ignored")).Single().Status);
        Assert.Equal("kept", (await store.GetCompositeProposalsAsync("kept")).Single().Status);
        Assert.Equal("accepted", (await store.GetCompositeProposalsAsync("accepted")).Single().Status);

        // The backup is a readable pre-repair snapshot.
        using var detail = await ReadMarkerDetailAsync(store);
        var backupPath = detail.RootElement.GetProperty("backup").GetString();
        Assert.True(File.Exists(backupPath));
        await using var backup = new SqliteConnection(
            "Data Source=" + backupPath + ";Mode=ReadOnly;Pooling=False");
        await backup.OpenAsync();
        await using var backupMarker = new SqliteCommand(
            "SELECT COUNT(*) FROM personal_genre_migration WHERE name = @name;", backup);
        backupMarker.Parameters.AddWithValue("name", PersonalGenreService.CommaListRepairMigrationName);
        Assert.Equal(0L, Convert.ToInt64(await backupMarker.ExecuteScalarAsync()));
        await using var backupSettings = new SqliteCommand(
            "SELECT vocabulary_edits_json FROM personal_genre_settings WHERE id = 1;", backup);
        Assert.Contains("Electronic, House, Techno, Soul",
            Convert.ToString(await backupSettings.ExecuteScalarAsync()));
    }

    [Fact]
    public async Task BackupFailure_LeavesBothListsAndMarkerUntouched()
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            SplitRules: [new PersonalGenreSplitRule("House, Soul", ["House", "Soul"])]));
        await store.UpsertCompositeProposalAsync(Unknown("House, Mystery"));
        var before = await store.GetSettingsAsync();
        // The repair backs up beside the database; a file where that directory
        // belongs makes the backup itself fail.
        await File.WriteAllTextAsync(Path.Combine(_directory, "genre-repair-backups"), "not a directory");
        var service = CreateService(store);

        await Assert.ThrowsAnyAsync<IOException>(() => service.RepairCommaJoinedListsAsync());

        Assert.False(await store.HasMigrationAsync(PersonalGenreService.CommaListRepairMigrationName));
        Assert.Equal(JsonSerializer.Serialize(before),
            JsonSerializer.Serialize(await store.GetSettingsAsync()));
        Assert.Single(await store.GetCompositeProposalsAsync("pending"));
        Assert.DoesNotContain(await store.GetCompositeProposalsAsync("pending"),
            item => item.RawValue == "Mystery");
    }

    [Fact]
    public async Task FailureAfterTheRuleEdit_BeforeFlagCleanup_RollsBackBothLists()
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            SplitRules: [new PersonalGenreSplitRule("House, Soul", ["House", "Soul"])]));
        await store.UpsertCompositeProposalAsync(Unknown("House, Mystery"));
        var before = await store.GetSettingsAsync();
        var service = CreateService(store,
            beforeCommitFailure: () => throw new InvalidOperationException("injected failure"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RepairCommaJoinedListsAsync());

        Assert.False(await store.HasMigrationAsync(PersonalGenreService.CommaListRepairMigrationName));
        Assert.Equal(JsonSerializer.Serialize(before),
            JsonSerializer.Serialize(await store.GetSettingsAsync()));
        var pending = Assert.Single(await store.GetCompositeProposalsAsync("pending"));
        Assert.Equal("House, Mystery", pending.RawValue);
        Assert.DoesNotContain(await store.GetCompositeProposalsAsync("pending"),
            item => item.RawValue == "Mystery");
    }

    [Fact]
    public async Task RerunAndRestart_AreNoOps_AndKeepTheFirstBackup()
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            SplitRules: [new PersonalGenreSplitRule("House, Soul", ["House", "Soul"])]));
        await store.UpsertCompositeProposalAsync(Unknown("House, Mystery"));
        var service = CreateService(store);
        await service.RepairCommaJoinedListsAsync();

        var settingsAfterFirst = JsonSerializer.Serialize(await store.GetSettingsAsync());
        var proposalsAfterFirst = JsonSerializer.Serialize(
            await store.GetCompositeProposalsAsync(status: null));
        var backupsAfterFirst = Directory.GetFiles(
            Path.Combine(_directory, "genre-repair-backups")).Length;

        // Same process, then a fresh store and service (a restart).
        await service.RepairCommaJoinedListsAsync();
        await CreateService(CreateStore()).RepairCommaJoinedListsAsync();

        Assert.Equal(settingsAfterFirst, JsonSerializer.Serialize(await store.GetSettingsAsync()));
        Assert.Equal(proposalsAfterFirst,
            JsonSerializer.Serialize(await store.GetCompositeProposalsAsync(status: null)));
        Assert.Equal(backupsAfterFirst, Directory.GetFiles(
            Path.Combine(_directory, "genre-repair-backups")).Length);
        Assert.True(await store.HasMigrationAsync(PersonalGenreService.CommaListRepairMigrationName));
    }

    [Fact]
    public async Task ConcurrentRepairAttempts_RepairOnce_WithoutDuplicatingChildren()
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            SplitRules: [new PersonalGenreSplitRule("House, Mystery, Soul", ["House", "Soul"])]));
        await store.UpsertCompositeProposalAsync(Unknown("House, Mystery, Soul"));
        var service = CreateService(store);

        await Task.WhenAll(
            service.RepairCommaJoinedListsAsync(),
            service.RepairCommaJoinedListsAsync());

        Assert.True(await store.HasMigrationAsync(PersonalGenreService.CommaListRepairMigrationName));
        var pending = Assert.Single(await store.GetCompositeProposalsAsync("pending"));
        Assert.Equal("Mystery", pending.RawValue);
        Assert.Equal(1, pending.Occurrences);
        Assert.Empty((await store.GetSettingsAsync()).SplitRules ?? []);
        Assert.Equal(1L, await MarkerCountAsync(store, PersonalGenreService.CommaListRepairMigrationName));
    }

    [Fact]
    public async Task CurrentSettingsRevisionConflict_RollsBackTheRepair()
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            MaxGenres: 3,
            SplitRules: [new PersonalGenreSplitRule("House, Soul", ["House", "Soul"])]));
        var service = CreateService(store, beforeRepairSave: async (scope, token) =>
        {
            // Another host changed settings after this repair read its revision.
            var current = await store.GetSettingsAsync(token, scope);
            await store.SaveSettingsAsync(current with { MaxGenres = 9 }, token, scope);
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.RepairCommaJoinedListsAsync());

        var after = await store.GetSettingsAsync();
        Assert.Equal(3, after.MaxGenres);
        Assert.Contains(after.SplitRules ?? [], rule => rule.SourceValue == "House, Soul");
        Assert.False(await store.HasMigrationAsync(PersonalGenreService.CommaListRepairMigrationName));
    }

    [Fact]
    public async Task ImportAfterTheMarker_CleansAggregateEntries_AndPreservesImportedPreferences()
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            SplitRules: [new PersonalGenreSplitRule("House, Soul", ["House", "Soul"])]));
        var service = CreateService(store, CreateProvider(store));
        await service.RepairCommaJoinedListsAsync();

        var imported = new PersonalGenreConfiguration(
            6,
            PersonalGenreTaxonomy.Version,
            DateTimeOffset.UtcNow,
            new PersonalGenreSettings(
                NormalizeGenreTags: true,
                TermEdits: [new PersonalGenreTermEdit("rnb", OriginalName: "RnB")],
                SplitRules: [new PersonalGenreSplitRule("House, Soul", ["House", "Soul"])]),
            [],
            [],
            [],
            Decisions: [],
            CompositeProposals:
            [
                Unknown("House, Mystery"),
                Unknown("Kept Child", status: "kept")
            ]);

        await service.ImportConfigurationAsync(imported);

        var settings = await store.GetSettingsAsync();
        Assert.DoesNotContain(settings.SplitRules ?? [], rule => rule.SourceValue == "House, Soul");
        Assert.Contains(settings.TermEdits ?? [], edit => edit.TaxonId == "rnb");
        var pending = Assert.Single(await store.GetCompositeProposalsAsync("pending"));
        Assert.Equal("Mystery", pending.RawValue);
        Assert.DoesNotContain(await store.GetCompositeProposalsAsync(status: null),
            item => item.RawValue == "House, Mystery");
        Assert.Equal("kept", Assert.Single(await store.GetCompositeProposalsAsync("kept")).Status);
        Assert.Equal(1L, await MarkerCountAsync(store, PersonalGenreService.CommaListRepairMigrationName));
    }

    [Fact]
    public async Task UndecodableEntries_StayVisibleForReview_AndAreReportedUnresolved()
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            SplitRules: [new PersonalGenreSplitRule("Zorp, Quux", ["Zorp"])]));
        await store.UpsertCompositeProposalAsync(Unknown("Foo, Bar"));
        var service = CreateService(store);

        await service.RepairCommaJoinedListsAsync();

        Assert.True(await store.HasMigrationAsync(PersonalGenreService.CommaListRepairMigrationName));
        var pending = Assert.Single(await store.GetCompositeProposalsAsync("pending"));
        Assert.Equal("Foo, Bar", pending.RawValue);
        Assert.Contains((await store.GetSettingsAsync()).SplitRules ?? [],
            rule => rule.SourceValue == "Zorp, Quux");
        using var detail = await ReadMarkerDetailAsync(store);
        Assert.Equal(JsonValueKind.Null, detail.RootElement.GetProperty("backup").ValueKind);
        var unresolved = detail.RootElement.GetProperty("unresolved")
            .EnumerateArray().Select(item => item.GetString()).ToArray();
        Assert.Contains(unresolved, item => item!.StartsWith("Foo, Bar:", StringComparison.Ordinal));
        Assert.Contains(unresolved, item => item!.StartsWith("Zorp, Quux:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LiteralCommaName_IsNeverSplit_AloneOrInsideAList()
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            SplitRules: [new PersonalGenreSplitRule("Folk, World, & Country, Rock", ["Folk", "Rock"])]));
        await store.UpsertCompositeProposalAsync(Unknown("Folk, World, & Country"));
        var service = CreateService(store);

        await service.RepairCommaJoinedListsAsync();

        // The alone value decodes to one known name, so it is not a list. The
        // ordinary reconciliation then settles it as a known accepted term.
        Assert.Empty(await store.GetCompositeProposalsAsync("pending"));
        var accepted = Assert.Single(await store.GetCompositeProposalsAsync("accepted"));
        Assert.Equal("Folk, World, & Country", accepted.RawValue);
        // The list rule is repaired and the comma name inside it is not flagged.
        Assert.Empty((await store.GetSettingsAsync()).SplitRules ?? []);
        Assert.DoesNotContain(await store.GetCompositeProposalsAsync(status: null),
            item => item.RawValue is "Folk" or "World" or "& Country");
    }

    [Fact]
    public async Task AutoSplitOff_KeepsTheGenuineCompositeForReview_InsteadOfTheList()
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            AutoSplitKnownTags: false,
            SplitRules:
            [
                new PersonalGenreSplitRule(
                    "World/African/African Dancehall, Soul", ["African Music", "African Dancehall"])
            ]));
        var service = CreateService(store);

        await service.RepairCommaJoinedListsAsync();

        Assert.Empty((await store.GetSettingsAsync()).SplitRules ?? []);
        var pending = Assert.Single(await store.GetCompositeProposalsAsync("pending"));
        Assert.Equal("World/African/African Dancehall", pending.RawValue);
    }

    [Fact]
    public async Task AcceptedAggregateWithoutManualEvidence_IsRepaired_AndOutputsStayEquivalent()
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            NormalizeGenreTags: true,
            AutoSplitKnownTags: true,
            SplitRules:
            [
                new PersonalGenreSplitRule("House, Soul", ["House", "Soul"]),
                new PersonalGenreSplitRule("House, Electronic", ["House", "Electronic"])
            ]));
        // The old review approved the whole list with identity-only decisions.
        await store.UpsertCompositeProposalAsync(Unknown(
            "House, Soul",
            fields: ["Genre"],
            status: "accepted",
            componentDecisions:
            [
                new PersonalGenreComponentDecision("House", PersonalGenreComponentDecision.UseIdentity),
                new PersonalGenreComponentDecision("Soul", PersonalGenreComponentDecision.UseIdentity)
            ]));
        await store.UpsertCompositeProposalAsync(Unknown(
            "House, Electronic", fields: ["Genre"], status: "accepted"));
        var before = await store.GetSettingsAsync();

        await CreateService(store, CreateProvider(store)).RepairCommaJoinedListsAsync();

        var after = await store.GetSettingsAsync();
        Assert.Empty(after.SplitRules ?? []);
        // No unrelated preference changed: only the repaired rule list differs.
        Assert.Equal(
            JsonSerializer.Serialize(before with { SplitRules = after.SplitRules }),
            JsonSerializer.Serialize(after));
        // The accepted rows stay as the archived original, not as active rules.
        var accepted = await store.GetCompositeProposalsAsync("accepted");
        Assert.Contains(accepted, item => item.RawValue == "House, Soul");
        Assert.Contains(accepted, item => item.RawValue == "House, Electronic");

        // Retiring the rule keeps every old output reachable: the stored list
        // decodes to the same individual Genre/Style names.
        var catalog = new PersonalGenreCatalog(await store.GetCustomTaxaAsync(), after.TermEdits);
        foreach (var (raw, expected) in new[]
                 {
                     ("House, Soul", new[] { "House", "Soul" }),
                     ("House, Electronic", new[] { "House", "Electronic" })
                 })
        {
            var decoded = GenreValueTokenizer.DecodeStorageList(
                raw,
                new GenreValueTokenizer.StorageDecodingContext(
                    null,
                    ",",
                    value => catalog.TryMatch(value, out _, out var match)
                        && string.Equals(
                            match.MatchedValue.Trim(), value.Trim(), StringComparison.OrdinalIgnoreCase)));
            Assert.Equal(
                expected.OrderBy(value => value, StringComparer.Ordinal),
                decoded.OrderBy(value => value, StringComparer.Ordinal));
        }
    }

    [Fact]
    public async Task AcceptedAggregateWithKeepMappingOrManualEvidence_IsPreserved()
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            SplitRules:
            [
                new PersonalGenreSplitRule("House, Techno", ["House", "Techno"], KeepCombined: true),
                new PersonalGenreSplitRule("House, Funk", ["House", "Funk"]),
                new PersonalGenreSplitRule("House, Jazz", ["House", "Jazz"])
            ]));
        await store.UpsertCompositeProposalAsync(Unknown(
            "House, Techno", fields: ["Genre"], status: "accepted"));
        await store.UpsertCompositeProposalAsync(Unknown(
            "House, Funk", fields: ["Genre"], status: "accepted"));
        await store.UpsertCompositeProposalAsync(Unknown(
            "House, Jazz",
            fields: ["Genre"],
            status: "accepted",
            componentDecisions:
            [
                new PersonalGenreComponentDecision(
                    "House",
                    PersonalGenreComponentDecision.Map,
                    TargetTaxonId: "house",
                    Name: "House",
                    Kind: "genre")
            ]));
        await store.UpsertDecisionAsync(new PersonalGenreDecision(
            0, "House, Funk", "house", Priority: 1000, Origin: "manual"));

        await CreateService(store, CreateProvider(store)).RepairCommaJoinedListsAsync();

        var rules = (await store.GetSettingsAsync()).SplitRules ?? [];
        Assert.Contains(rules, rule => rule.SourceValue == "House, Techno" && rule.KeepCombined);
        Assert.Contains(rules, rule => rule.SourceValue == "House, Funk");
        Assert.Contains(rules, rule => rule.SourceValue == "House, Jazz");
        using var detail = await ReadMarkerDetailAsync(store);
        var preserved = detail.RootElement.GetProperty("preserved")
            .EnumerateArray().Select(item => item.GetString()).ToArray();
        Assert.Contains(preserved, item => item!.StartsWith("House, Techno:", StringComparison.Ordinal));
        Assert.Contains(preserved, item => item!.StartsWith("House, Funk:", StringComparison.Ordinal));
        Assert.Contains(preserved, item => item!.StartsWith("House, Jazz:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AcceptedAggregateWithDefaultBlockIsAutomatic_IsRepaired_ButManualBlockIsPreserved()
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            SplitRules:
            [
                new PersonalGenreSplitRule("House, World", ["House", "World"]),
                new PersonalGenreSplitRule("House, Mystery", ["House", "Mystery"])
            ]));
        // Blocking a term the block list already blocks is what Auto-Split does
        // itself, so it is not evidence of a manual choice.
        await store.UpsertCompositeProposalAsync(Unknown(
            "House, World",
            fields: ["Genre"],
            status: "accepted",
            componentDecisions:
            [
                new PersonalGenreComponentDecision("House", PersonalGenreComponentDecision.UseIdentity),
                new PersonalGenreComponentDecision("World", PersonalGenreComponentDecision.Block)
            ]));
        // Blocking a term that is not blocked by default is a real user choice.
        await store.UpsertCompositeProposalAsync(Unknown(
            "House, Mystery",
            fields: ["Genre"],
            status: "accepted",
            componentDecisions:
            [
                new PersonalGenreComponentDecision("House", PersonalGenreComponentDecision.UseIdentity),
                new PersonalGenreComponentDecision("Mystery", PersonalGenreComponentDecision.Block)
            ]));

        await CreateService(store, CreateProvider(store)).RepairCommaJoinedListsAsync();

        var rules = (await store.GetSettingsAsync()).SplitRules ?? [];
        Assert.DoesNotContain(rules, rule => rule.SourceValue == "House, World");
        Assert.Contains(rules, rule => rule.SourceValue == "House, Mystery");
        using var detail = await ReadMarkerDetailAsync(store);
        var preserved = detail.RootElement.GetProperty("preserved")
            .EnumerateArray().Select(item => item.GetString()).ToArray();
        Assert.DoesNotContain(preserved, item => item!.StartsWith("House, World:", StringComparison.Ordinal));
        Assert.Contains(preserved, item => item!.StartsWith("House, Mystery:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StyleOnlyList_PendingChildKeepsFieldsAndOccurrences_NewChildInfersStyle()
    {
        var store = CreateStore();
        await store.SaveSettingsAsync(new PersonalGenreSettings(
            SplitRules:
            [
                new PersonalGenreSplitRule(
                    "African Dancehall, Afro House, Mystery, Fresh",
                    ["African Dancehall", "Afro House"])
            ]));
        // A child already flagged with its own field identity and history.
        await store.UpsertCompositeProposalAsync(Unknown(
            "Mystery", fields: ["Style"], occurrences: 3));
        var service = CreateService(store);

        await service.RepairCommaJoinedListsAsync();

        Assert.Empty((await store.GetSettingsAsync()).SplitRules ?? []);
        var pending = await store.GetCompositeProposalsAsync("pending");
        // The pending child is not re-observed: its fields and count are intact.
        var mystery = pending.Single(item => item.RawValue == "Mystery");
        Assert.Equal(["Style"], mystery.Fields);
        Assert.Equal(3, mystery.Occurrences);
        // A new child inherits the Style field the list's evidence agrees on.
        var fresh = pending.Single(item => item.RawValue == "Fresh");
        Assert.Equal(["Style"], fresh.Fields);
        Assert.Equal(1, fresh.Occurrences);
    }
}
