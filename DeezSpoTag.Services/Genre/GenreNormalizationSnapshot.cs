using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Core.Utils;

namespace DeezSpoTag.Services.Genre;

/// <summary>
/// The genre-normalization preferences, prepared once so consumers on hot paths
/// do not rebuild the lookup tables per file.
///
/// The values are owned by Genre Intelligence. This type only holds a prepared
/// view of them, which is what lets a download or a tag write apply the user's
/// spelling preferences without knowing where the preferences are stored or
/// touching the database on every track.
/// </summary>
public sealed class GenreNormalizationSnapshot
{
    /// <summary>The preferences a user gets before configuring anything.</summary>
    public static GenreNormalizationSnapshot Default { get; } = Create(
        false,
        PersonalGenreSettings.DefaultAliasRules,
        null,
        catalog: PersonalGenreCatalog.Default);

    private GenreNormalizationSnapshot(
        bool enabled,
        IReadOnlyDictionary<string, string> aliasMap,
        IReadOnlyList<string> blockList,
        IReadOnlyList<PersonalGenreConsolidation> consolidations,
        IReadOnlyList<PersonalGenreSplitRule> splitRules,
        IReadOnlySet<string> atomicKeys,
        IReadOnlyList<GenreSpellingConventionOption> spellingConventions)
    {
        Enabled = enabled;
        AliasMap = aliasMap;
        BlockList = blockList;
        Consolidations = consolidations;
        SplitRules = splitRules;
        AtomicKeys = atomicKeys;
        SpellingConventions = spellingConventions;
    }

    /// <summary>
    /// Whether normalization is switched on. The block list still applies when it
    /// is off, matching the behaviour the settings had before the move: a blocked
    /// value was never written regardless of the toggle.
    /// </summary>
    public bool Enabled { get; }

    /// <summary>Alias lookup, keyed the way the normalizer keys it.</summary>
    public IReadOnlyDictionary<string, string> AliasMap { get; }

    public IReadOnlyList<string> BlockList { get; }

    /// <summary>Explicit user decisions that one value is another genre.</summary>
    public IReadOnlyList<PersonalGenreConsolidation> Consolidations { get; }

    /// <summary>Approved one-to-many composite splits.</summary>
    public IReadOnlyList<PersonalGenreSplitRule> SplitRules { get; }

    /// <summary>Whole-value keys that composite tokenization must preserve.</summary>
    public IReadOnlySet<string> AtomicKeys { get; }

    /// <summary>Shared-word spelling preferences applied by every writer.</summary>
    public IReadOnlyList<GenreSpellingConventionOption> SpellingConventions { get; }

    public static GenreNormalizationSnapshot Create(
        bool enabled,
        IReadOnlyList<PersonalGenreAliasRule>? rules,
        IReadOnlyList<string>? blockList,
        IReadOnlyList<PersonalGenreConsolidation>? consolidations = null,
        IReadOnlyList<PersonalGenreSplitRule>? splitRules = null,
        PersonalGenreCatalog? catalog = null,
        IReadOnlyList<GenreSpellingConventionOption>? spellingConventions = null)
    {
        // A disabled rule stays in the stored document (so it can be re-enabled)
        // but has no normalization effect.
        var legacyRules = MergeDefaultAliasRules(rules, PersonalGenreSettings.DefaultAliasRules)
            .Where(rule => rule.Enabled)
            .Select(rule => new GenreTagAliasRule { Alias = rule.Alias, Canonical = rule.Canonical })
            .ToList();
        var aliasMap = (enabled
                ? GenreTagAliasNormalizer.BuildAliasMap(legacyRules)
                : new Dictionary<string, string>(StringComparer.Ordinal))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        // The effective Original name is the base spelling for that identity.
        // Map its id and every alias to it as well, so downloads, QuickTag and
        // AutoTag all converge on the same visible vocabulary name.
        if (catalog is not null)
        {
            foreach (var taxon in catalog.Taxa)
            {
                foreach (var value in new[] { taxon.Name, taxon.Id }.Concat(taxon.Aliases ?? []))
                {
                    var key = GenreTagAliasNormalizer.ToLookupKey(value);
                    if (key.Length > 0
                        && catalog.TryMatch(value, out var matched)
                        && string.Equals(matched.Id, taxon.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        aliasMap[key] = taxon.Name;
                    }
                }
            }
        }
        if (enabled)
        {
            // Remaining compatibility rules could not safely be expressed as a
            // vocabulary edit. When enabled, their exact replacement still wins.
            foreach (var rule in legacyRules)
            {
                // A same-identity rule only chooses a preferred spelling. It
                // must not turn a known term into a different identity here;
                // the preprocessor applies that guard on every read path.
                if (GenreTagAliasNormalizer.ToLookupKey(rule.Alias)
                    == GenreTagAliasNormalizer.ToLookupKey(rule.Canonical))
                {
                    continue;
                }
                var key = GenreTagAliasNormalizer.ToLookupKey(rule.Alias);
                if (!PersonalGenreSettings.DefaultAliasRules.Any(item =>
                        string.Equals(item.Canonical, rule.Canonical, StringComparison.Ordinal)
                        && GenreTagAliasNormalizer.ToLookupKey(item.Alias) == key))
                {
                    aliasMap[key] = rule.Canonical;
                }
            }
        }

        // Explicit cross-identity consolidations override the base spelling.
        foreach (var (key, spelling) in GenreNormalizationPreprocessor.ConsolidationAliases(consolidations, catalog))
        {
            aliasMap[key] = spelling;
        }

        var composites = (splitRules ?? [])
            .Where(rule => rule.Enabled && (rule.KeepCombined || rule.Parts.Count >= 2))
            .Select(rule => (Key: GenreTagAliasNormalizer.ToLookupKey(rule.SourceValue), Rule: rule))
            .Where(item => item.Key.Length > 0)
            .GroupBy(item => item.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First().Rule, StringComparer.Ordinal);
        var approved = composites.Where(pair => !pair.Value.KeepCombined)
            .ToDictionary(pair => pair.Key, pair => pair.Value.Parts, StringComparer.Ordinal);
        var keptCombined = composites.Where(pair => pair.Value.KeepCombined)
            .Select(pair => pair.Key).ToHashSet(StringComparer.Ordinal);

        var atomicKeys = new HashSet<string>(StringComparer.Ordinal);
        var slashKeys = new HashSet<string>(StringComparer.Ordinal);
        var listLabelKeys = new HashSet<string>(StringComparer.Ordinal);
        if (catalog is not null)
        {
            foreach (var taxon in catalog.Taxa)
            {
                foreach (var value in new[] { taxon.Name, taxon.Id }.Concat(taxon.Aliases ?? []))
                {
                    var key = GenreTagAliasNormalizer.ToLookupKey(value);
                    if (key.Length > 0)
                    {
                        atomicKeys.Add(key);
                        if (value.IndexOfAny(['/', '\\']) >= 0) slashKeys.Add(key);
                        if (value.IndexOfAny([',', ';']) >= 0) listLabelKeys.Add(key);
                    }
                }
            }
        }
        else
        {
            // Compatibility snapshots without a catalog still protect the whole
            // values named by legacy alias rules and consolidations.
            foreach (var rule in legacyRules)
            {
                var key = GenreTagAliasNormalizer.ToLookupKey(rule.Canonical);
                if (key.Length > 0 && !GenreTagAliasNormalizer.ContainsCompositeSeparator(rule.Canonical))
                {
                    atomicKeys.Add(key);
                }
            }
            foreach (var consolidation in consolidations ?? [])
            {
                var key = GenreTagAliasNormalizer.ToLookupKey(consolidation.WrittenSpelling);
                if (key.Length > 0 && !GenreTagAliasNormalizer.ContainsCompositeSeparator(consolidation.WrittenSpelling))
                {
                    atomicKeys.Add(key);
                }
            }
        }

        var effectiveBlockList = ExpandBlockedIdentities(
            blockList ?? GenreTagAliasNormalizer.DefaultBlockedGenres,
            catalog);
        atomicKeys.UnionWith(composites.Keys);
        atomicKeys.UnionWith(effectiveBlockList.Select(GenreTagAliasNormalizer.ToLookupKey).Where(key => key.Length > 0));
        slashKeys.ExceptWith(listLabelKeys);
        // A user's explicit list-to-one instruction is different from an inferred
        // slash alias. Preserve that authority, including when overlays clone the map.
        foreach (var rule in (consolidations ?? []).Where(rule => rule.Enabled))
            if (!string.IsNullOrEmpty(rule.SourceValue) && rule.SourceValue.IndexOfAny([',', ';']) >= 0)
                slashKeys.Remove(GenreTagAliasNormalizer.ToLookupKey(rule.SourceValue));
        if (enabled)
            foreach (var rule in legacyRules)
                if (rule.Alias.IndexOfAny([',', ';']) >= 0)
                    slashKeys.Remove(GenreTagAliasNormalizer.ToLookupKey(rule.Alias));
        return new GenreNormalizationSnapshot(
            enabled,
            GenreTagAliasNormalizer.WithCompositePreferences(aliasMap, approved, keptCombined, slashKeys),
            effectiveBlockList,
            consolidations ?? [],
            splitRules ?? [],
            atomicKeys,
            spellingConventions ?? []);
    }

    public static GenreNormalizationSnapshot Create(PersonalGenreSettings settings, PersonalGenreCatalog? catalog = null) => Create(
        settings.NormalizeGenreTags,
        settings.GenreTagAliasRules,
        settings.GenreTagBlockList,
        settings.Consolidations,
        settings.SplitRules,
        catalog,
        settings.SpellingConventions?
            .Select(item => new GenreSpellingConventionOption(item.Key, item.Spelling))
            .ToArray());

    /// <summary>
    /// Prepares the block list once as whole identities, not literal strings.
    /// </summary>
    /// <remarks>
    /// A user blocks a musical identity, not one spelling of it. Blocking
    /// "Rhythm and Blues" must also exclude "R&amp;B" on a direct Track or
    /// QuickTag write, which never asks the resolver. The catalog is the only
    /// authority that knows which spellings are one term, so identity keys are
    /// expanded here, where the catalog and the stored list are both available.
    /// An explicitly empty list stays empty, and a label shared by more than one
    /// term is left literal instead of guessing which identity was meant.
    /// </remarks>
    private static IReadOnlyList<string> ExpandBlockedIdentities(
        IReadOnlyList<string> blockList,
        PersonalGenreCatalog? catalog)
    {
        if (catalog is null || blockList.Count == 0)
        {
            return blockList;
        }

        var owners = new Dictionary<string, List<string[]>>(StringComparer.Ordinal);
        foreach (var taxon in catalog.Taxa)
        {
            var spellings = new[] { taxon.Name, taxon.Id }
                .Concat(taxon.Aliases ?? [])
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (spellings.Length == 0)
            {
                continue;
            }
            foreach (var key in spellings
                         .Select(GenreTagAliasNormalizer.ToLookupKey)
                         .Where(key => key.Length > 0)
                         .Distinct(StringComparer.Ordinal))
            {
                if (!owners.TryGetValue(key, out var list))
                {
                    owners[key] = list = new List<string[]>();
                }
                list.Add(spellings);
            }
        }

        var expanded = blockList.ToList();
        var seen = blockList
            .Select(GenreTagAliasNormalizer.ToLookupKey)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var value in blockList)
        {
            var key = GenreTagAliasNormalizer.ToLookupKey(value);
            if (key.Length == 0
                || !owners.TryGetValue(key, out var matching)
                || matching.Count != 1)
            {
                continue;
            }
            foreach (var spelling in matching[0])
            {
                var spellingKey = GenreTagAliasNormalizer.ToLookupKey(spelling);
                if (spellingKey.Length > 0 && seen.Add(spellingKey))
                {
                    expanded.Add(spelling);
                }
            }
        }

        return expanded;
    }

    /// <summary>
    /// Folds the shipped default rules into a user's list.
    ///
    /// This reproduces what the settings normalizer did on every save, and it is
    /// kept because it is user-visible behaviour: a user who never edited the list
    /// relies on the defaults, and a rule they added is never displaced by a
    /// default of the same name.
    ///
    /// Note the asymmetry with the block list, which is deliberate. The defaults
    /// are re-added here because the alias list has always been treated as a set
    /// of conventions to guarantee, whereas the block list has always been purely
    /// the user's own, so an emptied block list stays empty.
    /// </summary>
    public static IReadOnlyList<PersonalGenreAliasRule> MergeDefaultAliasRules(
        IReadOnlyList<PersonalGenreAliasRule>? configured,
        IReadOnlyList<PersonalGenreAliasRule> defaults)
    {
        var asLegacy = (IEnumerable<PersonalGenreAliasRule>? source) =>
            (source ?? [])
            .Select(rule => new GenreTagAliasRule
            {
                Alias = rule.Alias, Canonical = rule.Canonical, Enabled = rule.Enabled
            });

        var normalized = GenreTagAliasNormalizer.NormalizeRules(asLegacy(configured).ToList());
        var keys = new HashSet<string>(
            normalized.Select(rule => GenreTagAliasNormalizer.ToLookupKey(rule.Alias)),
            StringComparer.Ordinal);

        foreach (var rule in GenreTagAliasNormalizer.NormalizeRules(asLegacy(defaults).ToList()))
        {
            var key = GenreTagAliasNormalizer.ToLookupKey(rule.Alias);
            if (!string.IsNullOrWhiteSpace(key) && keys.Add(key))
            {
                normalized.Add(new GenreTagAliasRule { Alias = rule.Alias, Canonical = rule.Canonical });
            }
        }

        return normalized
            .Select(rule => new PersonalGenreAliasRule(rule.Alias, rule.Canonical, rule.Enabled))
            .ToArray();
    }
}
