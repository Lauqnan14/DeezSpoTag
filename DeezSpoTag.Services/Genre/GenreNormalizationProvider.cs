using DeezSpoTag.Core.Diagnostics;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Core.Utils;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DeezSpoTag.Services.Genre;

/// <summary>
/// Serves the current genre-normalization preferences to code that has no access
/// to the store.
///
/// Genre Intelligence owns the settings. Consumers that need them — the download
/// tagger, QuickTag, the AutoTag provider path — ask here rather than reading the
/// general application settings, which no longer own these values.
///
/// The value is cached and refreshed when Genre Intelligence settings are saved,
/// so a save takes effect immediately and a hot path does not hit the database
/// per track.
/// </summary>
public sealed class GenreNormalizationProvider : BackgroundService
{
    // Instance state, not static. The provider is a DI singleton, so the cache is
    // already shared by everything that matters; making it static as well would
    // let one instance's loaded value leak into another, which is invisible in
    // production and shows up as tests passing alone and failing together.
    private readonly SemaphoreSlim _gate = new(1, 1);
    private GenreNormalizationSnapshot _current = GenreNormalizationSnapshot.Default;
    private PersonalGenreStore.NormalizationRevision? _revision;
    private bool _loaded;

    private readonly PersonalGenreStore _store;
    private readonly ILogger<GenreNormalizationProvider> _logger;

    public GenreNormalizationProvider(
        PersonalGenreStore store,
        ILogger<GenreNormalizationProvider> logger)
    {
        _store = store;
        _logger = logger;
    }

    /// <summary>
    /// The last known preferences, without ever blocking.
    ///
    /// This is read from synchronous code paths that cannot await — a download
    /// tagging a file, a track being prepared — so it must never wait on the
    /// database. Until the first load it reports the shipped defaults, which is
    /// the same thing a fresh installation has, and priming happens during startup
    /// before any of those paths can run.
    /// </summary>
    public GenreNormalizationSnapshot Current => Volatile.Read(ref _current);

    /// <summary>Whether the cached value has been loaded from the store yet.</summary>
    public bool IsLoaded => Volatile.Read(ref _loaded);

    /// <summary>Reloads from the store. Called after Genre Intelligence settings are saved.</summary>
    public async Task<GenreNormalizationSnapshot> RefreshAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            // Read the revision first. If another host changes settings while the
            // snapshot is being assembled, the next check will still notice it.
            var revision = await _store.GetNormalizationRevisionAsync(cancellationToken);
            var settings = await _store.GetSettingsAsync(cancellationToken);
            if (settings.DataIssues.Count > 0)
            {
                // Do not publish a snapshot built from silently emptied preferences.
                // The recoverable guard below keeps the last good snapshot in memory.
                throw new InvalidOperationException(
                    "Stored Personal Genre preferences could not be read: "
                    + string.Join(", ", settings.DataIssues) + ".");
            }
            var custom = await _store.GetCustomTaxaAsync(cancellationToken);
            var catalog = new PersonalGenreCatalog(custom, settings.TermEdits);
            Volatile.Write(ref _current, GenreNormalizationSnapshot.Create(settings, catalog: catalog));
            Volatile.Write(ref _revision, revision);
            Volatile.Write(ref _loaded, true);
            return Volatile.Read(ref _current);
        }
        catch (Exception ex) when (ExpectedExceptionPolicy.IsRecoverable(ex))
        {
            // A transient database error must not stop a download or a tag write,
            // but it must not silently discard the user's preferences either.
            // Keep the last good snapshot when one has been loaded; only a process
            // that has never loaded anything falls back to inert defaults.
            _logger.LogWarning(ex, "Genre normalization preferences could not be loaded; keeping the last known preferences.");
            if (!_loaded)
            {
                Volatile.Write(ref _current, GenreNormalizationSnapshot.Default);
                Volatile.Write(ref _loaded, true);
            }
            return Volatile.Read(ref _current);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RefreshIfChangedAsync(CancellationToken cancellationToken = default)
    {
        var revision = await _store.GetNormalizationRevisionAsync(cancellationToken);
        if (revision != Volatile.Read(ref _revision))
        {
            await RefreshAsync(cancellationToken);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await RefreshIfChangedAsync(stoppingToken);
            }
            catch (Exception ex) when (ExpectedExceptionPolicy.IsRecoverable(ex))
            {
                _logger.LogWarning(ex, "Could not check for genre preference changes from another host; will retry.");
            }
        }
    }

    /// <summary>
    /// Copies the general application settings' genre-normalization values into
    /// Genre Intelligence, once.
    ///
    /// An existing installation may already have the toggle on, custom alias rules
    /// and a custom block list. Those are user preferences and have to survive the
    /// move, so they are imported rather than replaced by the defaults.
    ///
    /// The migration is marked as applied, so a later startup ignores the old
    /// values entirely. That is what stops this from reverting any change the user
    /// makes here afterwards.
    /// </summary>
    public const string LegacySettingsMigrationName = "genre-normalization-from-app-settings-v1";
    public const string NormalizationRulesMigrationName = "genre-normalization-rules-v2";
    public const string CombinedSplitRepairMigrationName = "combined-reference-split-repair-v4";
    public const string FinalNamePreferenceMigrationName = "final-name-preferences-v6";
    public const string DefaultBlockedGenresMigrationName = "default-blocked-genres-v7";
    private const string CompositeKeepMigrationName = "keep-combined-literally-v8";
    public const string StreamingAliasesMigrationName = "streaming-genre-aliases-v9";
    private const string LegacySettingsMissingDetail = "no legacy settings available";

    /// <summary>
    /// Runs the one-time import and then primes the cache.
    ///
    /// This is awaited during startup, before anything that reads the preferences
    /// can run. Doing it here rather than on first use is what keeps the
    /// synchronous read path free of a database round trip.
    /// </summary>
    public async Task MigrateAndPrimeAsync(
        DeezSpoTagSettings? legacy,
        CancellationToken cancellationToken = default)
    {
        await using (var scope = await _store.BeginWriteScopeAsync(cancellationToken))
        {
            var importedLate = await ImportLegacySettingsAsync(legacy, cancellationToken, scope);
            await MigrateNormalizationRulesAsync(cancellationToken, scope, importedLate);
            await RestoreCombinedSplitPreferencesAsync(cancellationToken, scope);
            await ApplyFinalNamePreferencesAsync(cancellationToken, scope, importedLate);
            if (!await _store.HasMigrationAsync(DefaultBlockedGenresMigrationName, cancellationToken, scope))
            {
                await _store.MarkMigrationAsync(DefaultBlockedGenresMigrationName,
                    "stock defaults only; explicit lists preserved", cancellationToken, scope);
            }
            await RestoreKeptCombinedPreferencesAsync(cancellationToken, scope);
            await PreserveStreamingAliasesAsync(cancellationToken, scope);
            await scope.CommitAsync(cancellationToken);
        }
        await RefreshAsync(cancellationToken);
    }

    public async Task MigrateLegacySettingsAsync(
        DeezSpoTagSettings? legacy,
        CancellationToken cancellationToken = default)
    {
        await using var scope = await _store.BeginWriteScopeAsync(cancellationToken);
        await ImportLegacySettingsAsync(legacy, cancellationToken, scope);
        await scope.CommitAsync(cancellationToken);
    }

    private async Task<bool> ImportLegacySettingsAsync(
        DeezSpoTagSettings? legacy, CancellationToken cancellationToken, PersonalGenreStore.WriteScope scope)
    {
        var importedLate = false;
        if (await _store.HasMigrationAsync(LegacySettingsMigrationName, cancellationToken, scope))
        {
            // A first startup may have had no settings file at all. A restored
            // volume or a copied configuration can make real preferences appear
            // later; that must still be imported instead of being frozen out.
            var detail = await _store.GetMigrationDetailAsync(LegacySettingsMigrationName, cancellationToken, scope);
            if (legacy is null || detail != LegacySettingsMissingDetail)
            {
                return false;
            }
            importedLate = true;
        }

        if (legacy is null)
        {
            await _store.MarkMigrationAsync(LegacySettingsMigrationName, LegacySettingsMissingDetail, cancellationToken, scope);
            return false;
        }

        var current = await _store.GetSettingsAsync(cancellationToken, scope);
        var defaults = PersonalGenreSettings.DefaultAliasRules;
        var currentUserRules = (current.GenreTagAliasRules ?? [])
            .Where(rule => !defaults.Any(item => SameRule(item, rule)))
            .ToArray();
        var incomingRules = (legacy.LegacyGenreNormalization.GenreTagAliasRules ?? [])
            .Where(rule => rule is not null && !string.IsNullOrWhiteSpace(rule.Alias) && !string.IsNullOrWhiteSpace(rule.Canonical))
            .Select(rule => new PersonalGenreAliasRule(
                rule.Alias.Trim(), rule.Canonical.Trim(), rule.Enabled));
        var importBlockList = current.GenreTagBlockList is null;
        var legacyBlocks = GenreTagAliasNormalizer.NormalizeBlockedValues(legacy.LegacyGenreNormalization.GenreTagBlockList);
        var stockKeys = new LegacyGenreNormalizationSettings().GenreTagBlockList
            .Select(GenreTagAliasNormalizer.ToLookupKey).ToHashSet(StringComparer.Ordinal);
        var isStockLegacyList = stockKeys.SetEquals(legacyBlocks.Select(GenreTagAliasNormalizer.ToLookupKey));
        // TermEdits may have been generated by the earlier final-name migration,
        // so they are preserved but do not prove the user chose the toggle.
        var hasExistingNormalization = (!importedLate && current.NormalizeGenreTags) || !importBlockList
            || currentUserRules.Length > 0
            || (current.SplitRules?.Count ?? 0) > 0
            || (current.Consolidations?.Count ?? 0) > 0;
        var migrated = current with
        {
            NormalizeGenreTags = hasExistingNormalization
                ? current.NormalizeGenreTags : legacy.LegacyGenreNormalization.NormalizeGenreTags,
            // The user's own rules are kept and the shipped defaults are folded
            // back in, which is what the settings normalizer used to do on save.
            GenreTagAliasRules = GenreNormalizationSnapshot.MergeDefaultAliasRules(
                currentUserRules.Concat(incomingRules).ToArray(),
                PersonalGenreSettings.DefaultAliasRules),
            // An explicit null in an old settings file used to restore the shipped
            // block list; treating it as an empty list silently unblocked values.
            GenreTagBlockList = current.GenreTagBlockList
                ?? (isStockLegacyList ? GenreTagAliasNormalizer.DefaultBlockedGenres : legacyBlocks.ToArray())
        };

        await _store.SaveSettingsAsync(migrated, cancellationToken, scope);
        var importedDetail = $"enabled={migrated.NormalizeGenreTags}; aliases={migrated.GenreTagAliasRules?.Count ?? 0}; blocked={migrated.GenreTagBlockList?.Count ?? 0}";
        await _store.MarkMigrationAsync(LegacySettingsMigrationName, importedDetail, cancellationToken, scope);
        // Replace a previous "no legacy settings" detail so a late import is one-shot.
        await _store.SetMigrationDetailAsync(LegacySettingsMigrationName, importedDetail, cancellationToken, scope);

        _logger.LogInformation(
            "Imported genre normalization preferences into Genre Intelligence: enabled={Enabled}, {AliasCount} alias rules, {BlockCount} blocked values.",
            migrated.NormalizeGenreTags,
            migrated.GenreTagAliasRules?.Count ?? 0,
            migrated.GenreTagBlockList?.Count ?? 0);
        return importedLate;
    }

    /// <summary>
    /// Moves legacy source → replacement rules into the vocabulary's original-name
    /// edits, split rules or consolidations. Shipped defaults stay in the default
    /// list; user rules become editable vocabulary changes without loss.
    /// </summary>
    private async Task MigrateNormalizationRulesAsync(
        CancellationToken cancellationToken, PersonalGenreStore.WriteScope scope, bool importedLate)
    {
        if (!importedLate && await _store.HasMigrationAsync(NormalizationRulesMigrationName, cancellationToken, scope))
        {
            return;
        }

        var settings = await _store.GetSettingsAsync(cancellationToken, scope);
        var custom = await _store.GetCustomTaxaAsync(cancellationToken, scope);
        var catalog = new PersonalGenreCatalog(custom, settings.TermEdits);
        var edits = (settings.TermEdits ?? []).ToList();
        var splitRules = (settings.SplitRules ?? []).ToList();
        var consolidations = (settings.Consolidations ?? []).ToList();
        var remaining = new List<PersonalGenreAliasRule>();
        var defaults = PersonalGenreSettings.DefaultAliasRules;

        foreach (var rule in settings.GenreTagAliasRules ?? [])
        {
            if (rule is null || string.IsNullOrWhiteSpace(rule.Alias) || string.IsNullOrWhiteSpace(rule.Canonical)) continue;
            // A disabled decision stays disabled. Migration must not turn it into
            // an enabled split, consolidation, term edit or spelling convention.
            if (!rule.Enabled)
            {
                remaining.Add(rule);
                continue;
            }
            if (!settings.NormalizeGenreTags || defaults.Any(item => SameRule(item, rule)))
            {
                remaining.Add(rule);
                continue;
            }

            // A legacy comma/semicolon target is an explicit list of output tags.
            // Check it before taxonomy lookup: punctuation-insensitive alias keys
            // make "Rap, HipHop" collide with the single alias "Rap/Hip-Hop".
            var explicitParts = rule.Canonical.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (explicitParts.Length > 1 && explicitParts.All(part => catalog.TryMatch(part, out var taxon)
                    && taxon.Kind is PersonalGenreTaxonKind.Genre or PersonalGenreTaxonKind.Style))
            {
                if (!splitRules.Any(item => SameSource(item.SourceValue, rule.Alias))
                    && !consolidations.Any(item => SameSource(item.SourceValue, rule.Alias)))
                    splitRules.Add(new PersonalGenreSplitRule(rule.Alias, explicitParts));
                continue;
            }

            var sourceMatches = catalog.TryMatch(rule.Alias, out var source);
            if (catalog.TryMatch(rule.Canonical, out var target))
            {
                if (target.Kind is not (PersonalGenreTaxonKind.Genre or PersonalGenreTaxonKind.Style)
                    || consolidations.Any(item => SameSource(item.SourceValue, rule.Alias))
                    || splitRules.Any(item => SameSource(item.SourceValue, rule.Alias)))
                {
                    remaining.Add(rule);
                    continue;
                }

                if (!sourceMatches)
                {
                    if (rule.Alias.IndexOfAny([',', ';']) >= 0)
                    {
                        // Keep an explicitly named list as a normalization decision,
                        // not a punctuation-insensitive taxonomy alias that would
                        // also authorize unrelated slash spellings implicitly.
                        consolidations.Add(new PersonalGenreConsolidation(
                            rule.Alias, target.Id, rule.Canonical, PreserveWrittenSpelling: true));
                        continue;
                    }
                    // The source spelling was never a taxonomy label. Preserve it
                    // as an alias of the target so it follows that term's current
                    // Original name instead of remaining a one-hop legacy rewrite.
                    if (!string.Equals(rule.Canonical, target.Name, StringComparison.Ordinal)
                        && !edits.Any(item => string.Equals(item.TaxonId, target.Id, StringComparison.OrdinalIgnoreCase)
                            && !string.IsNullOrWhiteSpace(item.OriginalName)))
                    {
                        consolidations.Add(new PersonalGenreConsolidation(
                            rule.Alias, target.Id, rule.Canonical, PreserveWrittenSpelling: true));
                        continue;
                    }
                    var index = edits.FindIndex(item => string.Equals(
                        item.TaxonId, target.Id, StringComparison.OrdinalIgnoreCase));
                    var existing = index >= 0 ? edits[index] : new PersonalGenreTermEdit(
                        target.Id,
                        OriginalName: target.Name,
                        Aliases: target.Aliases,
                        ParentIds: target.ParentIds);
                    var aliases = (existing.Aliases ?? target.Aliases ?? [])
                        .Append(rule.Alias)
                        .Where(alias => !string.IsNullOrWhiteSpace(alias))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                    existing = existing with { Aliases = aliases };
                    if (index >= 0)
                    {
                        edits[index] = existing;
                    }
                    else
                    {
                        edits.Add(existing);
                    }
                }
                else if (string.Equals(source.Id, target.Id, StringComparison.OrdinalIgnoreCase))
                {
                    var written = rule.Canonical;
                    var index = edits.FindIndex(item => string.Equals(
                        item.TaxonId, target.Id, StringComparison.OrdinalIgnoreCase));
                    if (index >= 0)
                    {
                        // A legacy rule must never replace a spelling the user has
                        // already chosen. Fold the older spelling in as an alias.
                        var existing = edits[index];
                        if (string.IsNullOrWhiteSpace(existing.OriginalName))
                        {
                            // This migration wrote the name from a rule. Keep that
                            // provenance so disabling the rule can restore the
                            // shipped name without touching an independent choice.
                            edits[index] = existing with
                            {
                                OriginalName = written,
                                GeneratedFromRule = rule.Alias,
                                GeneratedName = written
                            };
                        }
                        else if (!string.Equals(existing.OriginalName, written, StringComparison.OrdinalIgnoreCase))
                        {
                            var aliases = (existing.Aliases ?? target.Aliases ?? [])
                                .Append(written)
                                .Where(value => !string.IsNullOrWhiteSpace(value))
                                .Distinct(StringComparer.OrdinalIgnoreCase)
                                .ToArray();
                            edits[index] = existing with { Aliases = aliases };
                        }
                    }
                    else
                    {
                        edits.Add(new PersonalGenreTermEdit(
                            target.Id,
                            OriginalName: written,
                            Aliases: target.Aliases,
                            ParentIds: target.ParentIds,
                            GeneratedFromRule: rule.Alias,
                            GeneratedName: written));
                    }
                    // Same-identity spelling: keep the rule too. It is the handle
                    // the user can later disable or delete to undo the generated
                    // final name; the term edit carries the same provenance.
                    remaining.Add(rule);
                }
                else
                {
                    // Keep the spelling the user wrote, not the shipped taxonomy
                    // name, when a legacy rule crosses taxonomy identities.
                    consolidations.Add(new PersonalGenreConsolidation(rule.Alias, target.Id, rule.Canonical,
                        PreserveWrittenSpelling: !string.Equals(rule.Canonical, target.Name, StringComparison.Ordinal)
                            && !edits.Any(item => string.Equals(item.TaxonId, target.Id, StringComparison.OrdinalIgnoreCase)
                                && !string.IsNullOrWhiteSpace(item.OriginalName))));
                }
                continue;
            }

            var parts = GenreTagAliasNormalizer.NormalizeAndExpandValues(
                [rule.Canonical], aliasMap: null, splitComposite: true);
            if (parts.Count > 1
                && !splitRules.Any(item => SameSource(item.SourceValue, rule.Alias))
                && !consolidations.Any(item => SameSource(item.SourceValue, rule.Alias))
                && parts.All(part => catalog.TryMatch(part, out var partTaxon)
                    && partTaxon.Kind is PersonalGenreTaxonKind.Genre or PersonalGenreTaxonKind.Style))
            {
                // The user's canonical is an explicit instruction to write two
                // tags. Keep it as a split rule: source -> exactly those parts.
                // A combined spelling is only an alias when the user says so;
                // this rule came from the user's own saved preference.
                splitRules.Add(new PersonalGenreSplitRule(rule.Alias, parts));
                continue;
            }

            remaining.Add(rule);
        }

        foreach (var rule in PersonalGenreSettings.DefaultAliasRules)
        {
            if (!remaining.Any(item => string.Equals(item.Alias, rule.Alias, StringComparison.OrdinalIgnoreCase)))
            {
                remaining.Add(rule);
            }
        }

        await _store.SaveSettingsAsync(settings with
        {
            GenreTagAliasRules = remaining,
            TermEdits = edits,
            SplitRules = splitRules,
            Consolidations = consolidations
        }, cancellationToken, scope);
        await _store.MarkMigrationAsync(
            NormalizationRulesMigrationName,
            $"termEdits={edits.Count}; splitRules={splitRules.Count}; consolidations={consolidations.Count}; retained={remaining.Count}",
            cancellationToken, scope);

    }

    private static bool SameSource(string first, string second)
        => GenreTagAliasNormalizer.ToLookupKey(first) == GenreTagAliasNormalizer.ToLookupKey(second);

    private static bool SameRule(PersonalGenreAliasRule first, PersonalGenreAliasRule second)
        => SameSource(first.Alias, second.Alias)
            && string.Equals(first.Canonical, second.Canonical, StringComparison.Ordinal)
            && first.Enabled == second.Enabled;

    /// <summary>
    /// A previous redesign turned an explicit user split preference
    /// ("Rap/hip Hop" -> "Rap, HipHop") into aliases on the shipped hip-hop term
    /// and deleted the split rule. Restore the user's instruction on databases
    /// that were migrated by that build, and leave databases that still hold the
    /// original split rule untouched.
    /// </summary>
    private async Task RestoreCombinedSplitPreferencesAsync(
        CancellationToken cancellationToken, PersonalGenreStore.WriteScope scope)
    {
        if (await _store.HasMigrationAsync(CombinedSplitRepairMigrationName, cancellationToken, scope))
        {
            return;
        }

        var settings = await _store.GetSettingsAsync(cancellationToken, scope);
        var edits = (settings.TermEdits ?? []).ToList();
        var splits = (settings.SplitRules ?? []).ToList();
        var repaired = 0;

        var splitWasExplicit = splits.Any(rule => rule.Enabled && !rule.KeepCombined && IsCombinedRapReference(rule.SourceValue));
        foreach (var edit in edits.Where(item => splitWasExplicit
            && string.Equals(item.TaxonId, "hip-hop", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            var aliases = edit.Aliases ?? [];
            var injected = aliases.Where(IsCombinedRapAlias).ToArray();
            if (injected.Length == 0)
            {
                continue;
            }

            edits[edits.IndexOf(edit)] = edit with
            {
                Aliases = aliases.Where(alias => !IsCombinedRapAlias(alias)).ToArray()
            };
            repaired += injected.Length;
        }

        if (repaired > 0)
        {
            await _store.SaveSettingsAsync(settings with
            {
                TermEdits = edits
            }, cancellationToken, scope);
        }
        await _store.MarkMigrationAsync(
            CombinedSplitRepairMigrationName, $"repaired={repaired}", cancellationToken, scope);
        if (repaired > 0)
        {
            _logger.LogInformation(
                "Restored {Count} combined genre split preferences.", repaired);
        }
    }

    /// <summary>
    /// A same-identity preference such as "Hip-Hop" -> "HipHop" applies to the
    /// FINAL name of every term, not just the one term that was named in the
    /// preference. Aliases stay as captured from the sites. The previous final
    /// name is moved into the alias list so existing tags still resolve.
    /// </summary>
    private async Task ApplyFinalNamePreferencesAsync(
        CancellationToken cancellationToken, PersonalGenreStore.WriteScope scope, bool importedLate)
    {
        if (!importedLate && await _store.HasMigrationAsync(FinalNamePreferenceMigrationName, cancellationToken, scope))
        {
            return;
        }

        var settings = await _store.GetSettingsAsync(cancellationToken, scope);
        // Conventions seed the shipped final names. A genuine per-term Original
        // and a user's custom taxon are authoritative and must not be replaced.
        var baseCatalog = PersonalGenreCatalog.Default;
        var edits = (settings.TermEdits ?? []).ToList();
        var conventions = new List<GenreSpellingConventionOption>();

        // Compatibility defaults are not personal choices on a fresh/disabled
        // installation. Explicit term edits and spelling conventions still apply.
        foreach (var rule in settings.NormalizeGenreTags ? settings.GenreTagAliasRules ?? [] : [])
        {
            if (rule is null || !rule.Enabled
                || string.IsNullOrWhiteSpace(rule.Alias) || string.IsNullOrWhiteSpace(rule.Canonical))
            {
                continue;
            }
            var aliasKey = GenreTagAliasNormalizer.ToLookupKey(rule.Alias);
            var canonicalKey = GenreTagAliasNormalizer.ToLookupKey(rule.Canonical);
            if (aliasKey.Length > 0 && aliasKey == canonicalKey)
            {
                conventions.Add(new GenreSpellingConventionOption(aliasKey, rule.Canonical.Trim()));
            }
        }
        conventions.AddRange(settings.SpellingConventions?
            .Select(item => new GenreSpellingConventionOption(item.Key, item.Spelling)) ?? []);

        if (conventions.Count == 0)
        {
            await _store.MarkMigrationAsync(FinalNamePreferenceMigrationName, "renamed=0", cancellationToken, scope);
            return;
        }

        var applied = 0;
        foreach (var taxon in baseCatalog.Taxa)
        {
            var finalName = DeezSpoTag.Core.Utils.GenreSpellingConventions.Apply(taxon.Name, conventions);
            if (string.Equals(finalName, taxon.Name, StringComparison.Ordinal))
            {
                continue;
            }

            var index = edits.FindIndex(item => string.Equals(
                item.TaxonId, taxon.Id, StringComparison.OrdinalIgnoreCase));
            if (index >= 0 && (!string.IsNullOrWhiteSpace(edits[index].MergedInto)
                || (!string.IsNullOrWhiteSpace(edits[index].OriginalName)
                    && !string.Equals(edits[index].OriginalName, taxon.Name, StringComparison.Ordinal))))
            {
                continue;
            }
            // Only a name this migration creates is rule-owned. An existing
            // independently chosen name keeps its null provenance and is never
            // reverted when the rule is later disabled.
            // Find the rule whose shared spelling changed this name. A rule can
            // rewrite a whole term or only one word inside a compound name, so
            // match the convention that actually changed this taxon.
            var generatedBy = (settings.NormalizeGenreTags ? settings.GenreTagAliasRules ?? [] : [])
                .Where(rule => rule.Enabled && rule is not null)
                .FirstOrDefault(rule => conventions.Any(convention =>
                    string.Equals(GenreTagAliasNormalizer.ToLookupKey(rule.Alias),
                        convention.Key, StringComparison.Ordinal)
                    && string.Equals(rule.Canonical?.Trim(), convention.Spelling, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(
                        DeezSpoTag.Core.Utils.GenreSpellingConventions.Apply(taxon.Name, [convention]),
                        taxon.Name, StringComparison.Ordinal)))
                ?.Alias;
            var existing = index >= 0 ? edits[index] : new PersonalGenreTermEdit(
                taxon.Id,
                OriginalName: taxon.Name,
                Aliases: taxon.Aliases,
                ParentIds: taxon.ParentIds,
                GeneratedFromRule: generatedBy,
                GeneratedName: generatedBy is null ? null : finalName);
            var aliases = (existing.Aliases ?? [])
                .Append(taxon.Name)
                .Where(value => !string.IsNullOrWhiteSpace(value)
                    && !string.Equals(value, finalName, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var updated = existing with
            {
                OriginalName = finalName,
                Aliases = aliases,
                GeneratedFromRule = generatedBy ?? existing.GeneratedFromRule,
                GeneratedName = generatedBy is null ? existing.GeneratedName : finalName
            };
            if (index >= 0)
            {
                edits[index] = updated;
            }
            else
            {
                edits.Add(updated);
            }
            applied++;
        }

        if (applied > 0)
        {
            await _store.SaveSettingsAsync(settings with { TermEdits = edits }, cancellationToken, scope);
        }
        await _store.MarkMigrationAsync(
            FinalNamePreferenceMigrationName, $"renamed={applied}", cancellationToken, scope);
        if (applied > 0)
        {
            _logger.LogInformation("Applied the preferred spelling to {Count} final genre names.", applied);
        }
    }

    private async Task PreserveStreamingAliasesAsync(
        CancellationToken cancellationToken, PersonalGenreStore.WriteScope scope)
    {
        if (await _store.HasMigrationAsync(StreamingAliasesMigrationName, cancellationToken, scope)) return;
        var settings = await _store.GetSettingsAsync(cancellationToken, scope);
        var edits = (settings.TermEdits ?? []).ToList();
        var index = edits.FindIndex(edit => string.Equals(edit.TaxonId, "hip-hop", StringComparison.OrdinalIgnoreCase));
        var added = 0;
        if (index >= 0 && edits[index].Aliases is not null)
        {
            // An old saved alias list replaces the shipped list. Add the newly
            // recognized provider variants once, without changing the user's
            // chosen name or any explicit split/consolidation override.
            var aliases = edits[index].Aliases!.ToList();
            foreach (var alias in new[] { "Hip-Hop/Rap", "Rap/Hip-Hop" })
            {
                if (aliases.Any(value => SameSource(value, alias))) continue;
                aliases.Add(alias);
                added++;
            }
            if (added > 0)
            {
                edits[index] = edits[index] with { Aliases = aliases };
                await _store.SaveSettingsAsync(settings with { TermEdits = edits }, cancellationToken, scope);
            }
        }
        await _store.MarkMigrationAsync(StreamingAliasesMigrationName, $"aliasesAdded={added}", cancellationToken, scope);
    }

    private async Task RestoreKeptCombinedPreferencesAsync(
        CancellationToken cancellationToken, PersonalGenreStore.WriteScope scope)
    {
        if (await _store.HasMigrationAsync(CompositeKeepMigrationName, cancellationToken, scope))
        {
            return;
        }
        var settings = await _store.GetSettingsAsync(cancellationToken, scope);
        var rules = (settings.SplitRules ?? []).ToList();
        var keys = rules.Select(item => GenreTagAliasNormalizer.ToLookupKey(item.SourceValue))
            .Concat((settings.Consolidations ?? []).Select(item => GenreTagAliasNormalizer.ToLookupKey(item.SourceValue)))
            .ToHashSet(StringComparer.Ordinal);
        var initialCount = rules.Count;
        var kept = await _store.GetCompositeProposalsAsync("kept", cancellationToken, scope);
        foreach (var proposal in kept)
        {
            foreach (var value in (proposal.SourceValues ?? []).Append(proposal.RawValue))
            {
                var key = GenreTagAliasNormalizer.ToLookupKey(value);
                if (key.Length > 0 && keys.Add(key))
                {
                    rules.Add(new PersonalGenreSplitRule(value, [], KeepCombined: true));
                }
            }
        }
        if (rules.Count > initialCount)
        {
            await _store.SaveSettingsAsync(settings with { SplitRules = rules }, cancellationToken, scope);
        }
        await _store.MarkMigrationAsync(CompositeKeepMigrationName, $"kept={rules.Count - initialCount}", cancellationToken, scope);
    }

    private static bool IsCombinedRapReference(string? value)
    {
        var key = GenreTagAliasNormalizer.ToLookupKey(value);
        return key == "raphiphop" || key == "hiphoprap";
    }

    private static bool IsCombinedRapAlias(string? value) => IsCombinedRapReference(value);
}
