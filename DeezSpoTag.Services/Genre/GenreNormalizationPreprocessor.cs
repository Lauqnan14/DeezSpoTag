namespace DeezSpoTag.Services.Genre;

using DeezSpoTag.Core.Utils;

/// <summary>
/// Applies the shared genre-normalization preferences to the values read out of a
/// file, before Genre Cleanup classifies anything.
///
/// <para>
/// This is deliberately not a second normalizer. It calls
/// <see cref="GenreTagAliasNormalizer.NormalizeExpandFilterAndDedupeValues"/> with
/// exactly the arguments AutoTag's own <c>SanitizeGenres</c> passes, so one
/// implementation of "what does the user's saved preference do to this value"
/// serves downloads, QuickTag, the AutoTag provider stage and Genre Intelligence.
/// A change to the shared algorithm therefore cannot silently diverge between
/// them.
/// </para>
/// <para>
/// Normalization is preprocessing, not classification. It answers "what spelling
/// does the user want written" and "which values did the user forbid"; it does not
/// decide whether a value is a Genre or a Style. That decision belongs to the
/// cleanup classification, which runs afterwards.
/// </para>
/// <para>
/// The original value is never discarded. Every surviving observation keeps both
/// its raw spelling and its normalized spelling, and every removed value is
/// reported with the reason it was removed, so the decision trail can explain a
/// removal instead of leaving a silent gap.
/// </para>
/// </summary>
public static class GenreNormalizationPreprocessor
{
    /// <summary>
    /// The fields that carry genre meaning and therefore obey the genre
    /// preferences exactly as AutoTag applies them.
    /// </summary>
    private static readonly PersonalGenreTaxonKind[] NormalizedFields =
    [
        PersonalGenreTaxonKind.Genre,
        PersonalGenreTaxonKind.Style,
        PersonalGenreTaxonKind.Substyle,
        PersonalGenreTaxonKind.Context,
        PersonalGenreTaxonKind.Scene,
        PersonalGenreTaxonKind.Language,
        PersonalGenreTaxonKind.Mood
    ];

    /// <summary>
    /// Normalizes a snapshot.
    /// </summary>
    /// <param name="snapshot">The values read from the file.</param>
    /// <param name="normalization">
    /// The user's saved preferences. A null snapshot means normalization has never
    /// been configured, which is the same state as the shipped defaults: no alias
    /// rewriting and the standard block list.
    /// </param>
    /// <returns>
    /// The surviving observations, each carrying its original and normalized
    /// spelling, plus every value that was removed and why.
    /// </returns>
    public static GenreNormalizationResult Apply(
        GenreSemanticSnapshot? snapshot,
        GenreNormalizationSnapshot? normalization,
        PersonalGenreCatalog? catalog = null,
        IReadOnlySet<string>? decisionKeys = null)
    {
        normalization ??= GenreNormalizationSnapshot.Default;
        catalog ??= PersonalGenreCatalog.Default;
        // Consolidations are explicit user decisions, so they are layered on top
        // of the guard that otherwise refuses to rename one taxonomy term into
        // another. They apply whether or not the legacy alias toggle is on.
        var aliases = new Dictionary<string, string>(
            GetSpellingAliases(normalization.AliasMap, catalog),
            StringComparer.Ordinal);
        foreach (var (key, spelling) in ConsolidationAliases(normalization.Consolidations, catalog))
        {
            aliases[key] = spelling;
        }
        var aliasMap = GenreTagAliasNormalizer.WithAliasesFrom(normalization.AliasMap, aliases);
        // Explicit composite preferences (approved splits / keep-combined) win
        // first. Otherwise a value containing a list separator is never atomic
        // here: catalog lookup keys strip punctuation, so "Country, Folk"
        // would falsely match the "country folk" Style term and a blocked
        // piece inside a comma list would survive as part of a preserved value.
        // The one exception is a value that is exactly a stored catalog name
        // or alias (matched label compared verbatim), such as the canonical
        // "Folk, World, & Country" term: its punctuation is part of the name,
        // not a list separator between values.
        Func<string, bool> isAtomic = value =>
            GenreTagAliasNormalizer.HasCompositePreference(value, aliasMap)
            || (value.Contains(',') || value.Contains(';')
                ? catalog.TryMatch(value, out _, out var match)
                    && string.Equals(match.MatchedValue.Trim(), value.Trim(), StringComparison.OrdinalIgnoreCase)
                : GenreTermRecognizer.IsWholeValueRecognized(value, catalog, normalization));

        if (snapshot is null || snapshot.Observations.Count == 0)
        {
            return new GenreNormalizationResult(
                Array.Empty<GenreTagObservation>(),
                Array.Empty<RemovedGenreTagValue>());
        }

        var kept = new List<GenreTagObservation>();
        var removed = new List<RemovedGenreTagValue>();

        foreach (var group in snapshot.Observations
                     .Where(item => NormalizedFields.Contains(item.InputField))
                     .GroupBy(item => (item.InputField, Tag: item.PhysicalTag ?? string.Empty)))
        {
            var field = group.Key.InputField;
            var originals = group
                .Select(item => item with { RawValue = (item.RawValue ?? string.Empty).Trim() })
                .Where(item => item.RawValue.Length > 0)
                .ToList();
            if (originals.Count == 0)
            {
                continue;
            }

            // Genre and Style are one musical vocabulary. A blocked identity is
            // blocked wherever it was stored. Composite splitting still belongs to
            // the genre-normalization toggle, and a recognized whole term is not
            // split. Context, Scene and Language keep alias spelling only.
            // Mood obeys the same block list and spelling aliases as the musical
            // fields: a blocked mood word must not survive just because it was
            // stored in MOOD. Composite splitting stays Genre-only.
            var musical = field is PersonalGenreTaxonKind.Genre
                or PersonalGenreTaxonKind.Style
                or PersonalGenreTaxonKind.Substyle
                or PersonalGenreTaxonKind.Mood;
            var splitComposite = field == PersonalGenreTaxonKind.Genre && normalization.Enabled;

            var normalized = GenreTagAliasNormalizer.NormalizeWithEvidence(
                originals.Select(item => item.RawValue),
                musical ? aliasMap : aliases,
                splitComposite,
                blockedValues: musical ? normalization.BlockList : null,
                isAtomic: isAtomic,
                spellingConventions: normalization.SpellingConventions);

            var order = 0;
            var seen = new HashSet<(string Output, string? DecisionSource)>();
            foreach (var (original, result) in originals.Zip(normalized))
            {
                if (result.Values.Count == 0)
                {
                    removed.Add(new RemovedGenreTagValue(
                        original.RawValue, field, DescribeRemoval(original.RawValue, normalization, musical), original.Origin));
                    continue;
                }

                var source = original.OriginalValue ?? result.Original;
                var sourceKey = GenreTagAliasNormalizer.ToLookupKey(source);
                var decisionSource = decisionKeys?.Contains(sourceKey) == true ? sourceKey : null;
                foreach (var value in result.Values)
                {
                    var outputKey = GenreTagAliasNormalizer.ToLookupKey(value);
                    if (!seen.Add((outputKey, decisionSource))) continue;
                    kept.Add(original with
                    {
                        RawValue = value,
                        Order = order++,
                        OriginalValue = source,
                        KeepCombined = musical && GenreTagAliasNormalizer.IsKeptCombined(value, aliasMap)
                    });
                }
            }
        }

        // Anything the resolver does not understand is passed through rather than
        // being silently dropped, and keeps a position after the cleaned fields.
        var passthrough = 0;
        foreach (var observation in snapshot.Observations
                     .Where(item => !NormalizedFields.Contains(item.InputField)))
        {
            kept.Add(observation with { Order = passthrough++ });
        }

        return new GenreNormalizationResult(kept, removed);
    }

    /// <summary>
    /// Drops a normalization alias that would rename one taxonomy term into a
    /// different one. Spelling preferences stay. A change of musical identity is
    /// a mapping, and it has to stay visible as a mapping.
    /// </summary>
    public static IReadOnlyDictionary<string, string> GetSpellingAliases(
        IReadOnlyDictionary<string, string> aliasMap,
        PersonalGenreCatalog catalog)
    {
        if (aliasMap.Count == 0)
        {
            return aliasMap;
        }

        var kept = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, canonical) in aliasMap)
        {
            var sourceMatches = catalog.TryMatch(key, out var source);
            var targetMatches = catalog.TryMatch(canonical, out var target);
            if (sourceMatches && targetMatches
                && !string.Equals(source.Id, target.Id, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            kept[key] = canonical;
        }

        return kept;
    }

    /// <summary>
    /// The alias entries produced by explicit consolidation choices. Shared with
    /// the final tag writer so the spelling written to a file matches the one
    /// normalization used for classification.
    /// </summary>
    public static IEnumerable<KeyValuePair<string, string>> ConsolidationAliases(
        IEnumerable<PersonalGenreConsolidation>? consolidations,
        PersonalGenreCatalog? catalog = null)
    {
        foreach (var consolidation in consolidations ?? [])
        {
            if (!consolidation.Enabled)
            {
                continue;
            }

            var key = GenreTagAliasNormalizer.ToLookupKey(consolidation.SourceValue);
            var spelling = !consolidation.PreserveWrittenSpelling
                && catalog is not null && catalog.TryGetById(consolidation.TargetTaxonId, out var target)
                ? target.Name
                : consolidation.WrittenSpelling?.Trim();
            if (key.Length > 0 && !string.IsNullOrWhiteSpace(spelling))
            {
                yield return new KeyValuePair<string, string>(key, spelling);
            }
        }
    }

    /// <summary>
    /// Says why a value disappeared, so the decision trail records the actual
    /// cause rather than a generic "removed".
    /// </summary>
    private static string DescribeRemoval(string raw, GenreNormalizationSnapshot normalization, bool musical)
    {
        if (!musical)
        {
            return $"'{raw}' normalized to nothing.";
        }

        var key = GenreTagAliasNormalizer.ToLookupKey(raw);
        var blocked = normalization.BlockList
            .Select(GenreTagAliasNormalizer.ToLookupKey)
            .Where(candidate => candidate.Length > 0)
            .ToHashSet(StringComparer.Ordinal);

        return blocked.Contains(key)
            ? $"'{raw}' is blocked by the saved Genre Normalization block list."
            : $"'{raw}' was removed by the saved Genre Normalization preferences.";
    }
}

/// <summary>
/// The outcome of applying the shared normalization preferences to one file.
/// </summary>
/// <param name="Observations">
/// The values that survived, each carrying the value as it was found in the file
/// and the spelling the user's preferences produce from it.
/// </param>
/// <param name="Removed">
/// Every value the preferences removed, with the reason. A blocked value is never
/// silently dropped: it is reported here so the run can explain it.
/// </param>
public sealed record GenreNormalizationResult(
    IReadOnlyList<GenreTagObservation> Observations,
    IReadOnlyList<RemovedGenreTagValue> Removed);

/// <summary>
/// One value the shared normalization preferences removed from a file.
/// </summary>
/// <param name="Value">The value exactly as it was found in the file.</param>
/// <param name="InputField">The file field it was read from.</param>
/// <param name="Reason">Why it was removed, in terms a user can act on.</param>
/// <param name="Origin">Whether AutoTag wrote it or it was already in the file.</param>
public sealed record RemovedGenreTagValue(
    string Value,
    PersonalGenreTaxonKind InputField,
    string Reason,
    GenreObservationOrigin Origin = GenreObservationOrigin.PostPlatform);
