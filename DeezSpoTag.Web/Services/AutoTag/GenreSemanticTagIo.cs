using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Core.Utils;
using DeezSpoTag.Services.Genre;
using static DeezSpoTag.Web.Services.AutoTag.LocalAutoTagRunner;

namespace DeezSpoTag.Web.Services.AutoTag;

/// <summary>
/// The single place that knows how DeezSpoTag reads and writes semantic tags.
///
/// AutoTag and Genre Intelligence must agree on what a field means and how it is
/// encoded for each container — ID3 frames, Vorbis comments and MP4 atoms are
/// not interchangeable, and a reader that guesses produces silent data loss.
/// Both sides call these methods, so there is exactly one definition of the
/// mapping between a semantic field and its physical representation.
/// </summary>
internal static class GenreSemanticTagIo
{
    /// <summary>
    /// Physical tag names that store Style / Sub-genre. They are storage
    /// locations for one musical dimension, not separate classifications.
    /// </summary>
    internal static class StylePhysicalFields
    {
        internal static readonly string[] StandardNames = ["STYLE", "SUBGENRE", "SUB-GENRE", "SUB_GENRE", "SUBSTYLE"];

        internal static IReadOnlyList<string> DiscoveryNames(string? configuredStyleField)
        {
            var names = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Add(configuredStyleField);
            foreach (var name in StandardNames)
            {
                Add(name);
            }

            return names;

            void Add(string? name)
            {
                var trimmed = name?.Trim() ?? string.Empty;
                if (trimmed.Length == 0 || !seen.Add(trimmed))
                {
                    return;
                }

                names.Add(trimmed);
            }
        }
    }

    /// <summary>
    /// Reads every semantic field out of an open file, preserving the order
    /// within each field.
    ///
    /// Style values are collected from every recognized Style / Sub-genre tag.
    /// Each value keeps the physical tag it came from. A recognized whole term
    /// is not split on a comma or a slash.
    /// </summary>
    internal static GenreSemanticSnapshot ReadSnapshot(
        TagLib.File file,
        string extension,
        string stylesTagName,
        PersonalGenreCatalog? catalog = null,
        GenreNormalizationSnapshot? normalization = null,
        bool keepDuplicateValues = false)
    {
        catalog ??= PersonalGenreCatalog.Default;
        var atomic = new Func<string, bool>(value =>
            GenreTermRecognizer.IsWholeValueRecognized(value, catalog, normalization));
        var normalizationEnabled = normalization?.Enabled == true;
        var observations = new List<GenreTagObservation>();

        observations.AddRange(ReadObservations(
            PersonalGenreTaxonKind.Genre, "GENRE", file.Tag.Genres ?? [], extension, normalizationEnabled, atomic, keepDuplicateValues));
        foreach (var tag in StylePhysicalFields.DiscoveryNames(stylesTagName))
        {
            observations.AddRange(ReadObservations(
                PersonalGenreTaxonKind.Style, tag, LocalAutoTagRunner.ReadRawTagValues(file, extension, tag),
                extension, normalizationEnabled, atomic, keepDuplicateValues));
        }

        // Mood lives in TMOO on ID3 and MOOD elsewhere. An MP3 may also carry
        // a TXXX MOOD from older writers, so all three spellings are read and
        // the per-field de-duplication in ReadObservations collapses repeats.
        // The TXXX copy must be read by its description: ReadRawTagValues only
        // sees four-character text frames, and dropping it here would lose the
        // value when the writer later removes the frame.
        var moodValues = extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase)
            ? LocalAutoTagRunner.ReadRawTagValues(file, extension, "TMOO")
                .Concat(LocalAutoTagRunner.ReadRawTagValues(file, extension, "MOOD"))
                .Concat(ReadLegacyId3UserFrame(file, "MOOD"))
            : LocalAutoTagRunner.ReadRawTagValues(file, extension, "MOOD");
        observations.AddRange(ReadObservations(
            PersonalGenreTaxonKind.Mood, "MOOD", moodValues,
            extension, normalizationEnabled, atomic, keepDuplicateValues));

        observations.AddRange(ReadObservations(
            PersonalGenreTaxonKind.Context, "CONTEXT", LocalAutoTagRunner.ReadRawTagValues(file, extension, "CONTEXT"),
            extension, normalizationEnabled, atomic, keepDuplicateValues));
        observations.AddRange(ReadObservations(
            PersonalGenreTaxonKind.Scene, "SCENE", LocalAutoTagRunner.ReadRawTagValues(file, extension, "SCENE"),
            extension, normalizationEnabled, atomic, keepDuplicateValues));
        observations.AddRange(ReadObservations(
            PersonalGenreTaxonKind.Language, LocalAutoTagRunner.LanguageTagName,
            LocalAutoTagRunner.ReadRawTagValues(file, extension, LocalAutoTagRunner.LanguageTagName),
            extension, normalizationEnabled, atomic, keepDuplicateValues));

        return new GenreSemanticSnapshot(observations, DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Reads the values of an ID3v2 TXXX frame by its description. Legacy
    /// writers stored MOOD this way; the canonical reader must see the same
    /// evidence the writer is about to remove.
    /// </summary>
    private static IEnumerable<string> ReadLegacyId3UserFrame(TagLib.File file, string description)
    {
        if (file.GetTag(TagLib.TagTypes.Id3v2, false) is not TagLib.Id3v2.Tag id3)
        {
            return [];
        }

        return id3.GetFrames<TagLib.Id3v2.UserTextInformationFrame>("TXXX")
            .Where(frame => string.Equals(frame.Description, description, StringComparison.OrdinalIgnoreCase))
            .SelectMany(frame => frame.Text ?? Array.Empty<string>())
            .Where(value => !string.IsNullOrWhiteSpace(value));
    }

    private static List<GenreTagObservation> ReadObservations(
        PersonalGenreTaxonKind field,
        string physicalTag,
        IEnumerable<string> rawValues,
        string extension,
        bool normalizationEnabled,
        Func<string, bool> atomic,
        bool keepDuplicateValues)
    {
        var observations = new List<GenreTagObservation>();
        var order = 0;
        var seen = keepDuplicateValues ? null : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in rawValues)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            foreach (var token in GenreValueTokenizer.Tokenize(raw.Trim(), extension, normalizationEnabled, atomic))
            {
                if (seen is not null && !seen.Add(token))
                {
                    continue;
                }

                observations.Add(new GenreTagObservation(token, field, order++)
                {
                    PhysicalTag = physicalTag,
                    // Keep the value as it appeared in the file so composite
                    // proposals and the decision trail can refer to the original.
                    OriginalValue = raw.Trim()
                });
            }
        }

        return observations;
    }

    /// <summary>
    /// Whether a raw value actually represents several values.
    ///
    /// An ID3v2 frame and an MP4 free-form atom both store a multi-value tag as
    /// one separator-joined string, so a raw read returns "Trap, Southern
    /// Hip-Hop" where a Vorbis comment returns two entries. Splitting is what the
    /// AutoTag writer does when it composes such a field, so a reader that does
    /// not split sees one value that can never match the taxonomy.
    ///
    /// Only these two containers are split. A Vorbis comment is genuinely
    /// multi-valued, and splitting a value that legitimately contains a comma —
    /// which is legal inside a quoted Vorbis field — would corrupt it.
    /// </summary>
    internal static IEnumerable<string> SplitComposite(string value, string extension)
        => GenreValueTokenizer.Tokenize(value, extension, normalizationEnabled: false);

    /// <summary>
    /// Resolves the physical tag name for a semantic field.
    ///
    /// Style honours the user's configured custom tag per container, because
    /// AutoTag already lets them place it wherever they like. The remaining
    /// dimensions use fixed names and are written only when explicitly enabled.
    /// </summary>
    internal static string RawTagName(PersonalGenreTaxonKind field, string stylesTagName)
        => field switch
        {
            PersonalGenreTaxonKind.Style => stylesTagName,
            PersonalGenreTaxonKind.Genre => "TCON",
            PersonalGenreTaxonKind.Language => LocalAutoTagRunner.LanguageTagName,
            _ => field.ToString().ToUpperInvariant()
        };

    /// <summary>
    /// Builds the final semantic payload: what each field should contain once
    /// Genre Intelligence is done. Genre and Style honor the run capitalization
    /// preference, followed by the supplied saved spelling preferences.
    /// Standalone callers without normalization use the default display spelling.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The resolved dimensions are the authoritative state, written with the display
    /// spelling DeezSpoTag already applies to genres. The researched master stays the
    /// semantic authority: it decides what a value <em>is</em>, and this step decides
    /// only how it is written, so a term the master publishes in lowercase does not
    /// reach a file in lowercase by default. Explicit saved spelling rules take
    /// precedence over display formatting without changing the classified identity.
    /// </para>
    /// <para>
    /// A preserved unmapped value is merged back into the field it was originally
    /// read from, which is the one place a value is written to a field other than its
    /// resolved dimension. That is deliberate: the taxonomy cannot say what an unknown
    /// value means, so the user's own placement is the only information there is. It
    /// is also left exactly as written, because a value cleanup was told not to
    /// understand is not one cleanup is entitled to restyle.
    /// </para>
    /// <para>
    /// Deduplication is case-insensitive and keeps the first spelling seen, so a
    /// value appearing in both snapshots produces one entry rather than two.
    /// </para>
    /// </remarks>
    internal static IReadOnlyDictionary<PersonalGenreTaxonKind, List<string>> PlanFields(
        PersonalGenreResolution resolution,
        bool capitalizeGenres = true,
        string? canonicalStyleField = null,
        GenreNormalizationSnapshot? normalization = null,
        PersonalGenreCatalog? catalog = null,
        IReadOnlyList<DeezSpoTag.Services.Genre.PersonalGenreSpellingConvention>? spellingConventions = null)
    {
        canonicalStyleField = string.IsNullOrWhiteSpace(canonicalStyleField) ? "STYLE" : canonicalStyleField.Trim();
        var spellingAliases = new Dictionary<string, string>(StringComparer.Ordinal);
        if (normalization is not null)
        {
            foreach (var pair in GenreNormalizationPreprocessor.GetSpellingAliases(
                         normalization.AliasMap, catalog ?? PersonalGenreCatalog.Default))
            {
                spellingAliases[pair.Key] = pair.Value;
            }
        }

        // Explicit consolidations override the identity-level guard and must be
        // applied by the writer too, not only by preprocessing.
        foreach (var pair in GenreNormalizationPreprocessor.ConsolidationAliases(
                     normalization?.Consolidations, catalog ?? PersonalGenreCatalog.Default))
        {
            // Once a real classification is present, its identity is final.
            // Normalizing its name again could override a saved decision, lock,
            // or an explicit part of an approved split.
            if (!resolution.Classifications.Any(item =>
                GenreTagAliasNormalizer.ToLookupKey(item.Name) == pair.Key))
            {
                spellingAliases[pair.Key] = pair.Value;
            }
        }
        var legacySpellings = ResolveLegacySpellings(resolution, normalization);
        var context = new GenreFieldPlanContext(
            capitalizeGenres,
            spellingAliases,
            normalization,
            spellingConventions,
            legacySpellings,
            new Dictionary<PersonalGenreTaxonKind, List<string>>(),
            new Dictionary<PersonalGenreTaxonKind, HashSet<string>>());

        AddValues(context, PersonalGenreTaxonKind.Genre, resolution.Genres);
        AddValues(context, PersonalGenreTaxonKind.Style, resolution.Styles);
        // Legacy Substyle lists are the same musical dimension as Style.
        AddValues(context, PersonalGenreTaxonKind.Style, resolution.Substyles);
        AddValues(context, PersonalGenreTaxonKind.Mood, resolution.Moods);
        AddValues(context, PersonalGenreTaxonKind.Context, resolution.Contexts);
        AddValues(context, PersonalGenreTaxonKind.Scene, resolution.Scenes);
        AddValues(context, PersonalGenreTaxonKind.Language, resolution.Languages);

        // A value the taxonomy does not know returns to the field it was read
        // from. An unknown stored in a non-canonical Style tag stays there. It is
        // not copied into the canonical Style field, and it is not restyled.
        foreach (var preserved in resolution.Preserved)
        {
            var field = preserved.InputField == PersonalGenreTaxonKind.Substyle
                ? PersonalGenreTaxonKind.Style
                : preserved.InputField;
            if (field == PersonalGenreTaxonKind.Style
                && IsAlternateStyleTag(preserved.PhysicalTag, canonicalStyleField))
            {
                continue;
            }

            AddValues(context, field, [preserved.Value], format: false);
        }

        return context.Plan;
    }

    private sealed record GenreFieldPlanContext(
        bool CapitalizeGenres,
        IReadOnlyDictionary<string, string>? SpellingAliases,
        GenreNormalizationSnapshot? Normalization,
        IReadOnlyList<DeezSpoTag.Services.Genre.PersonalGenreSpellingConvention>? SpellingConventions,
        IReadOnlyDictionary<(PersonalGenreTaxonKind, string), string> LegacySpellings,
        Dictionary<PersonalGenreTaxonKind, List<string>> Plan,
        Dictionary<PersonalGenreTaxonKind, HashSet<string>> Seen);

    private static Dictionary<(PersonalGenreTaxonKind, string), string> ResolveLegacySpellings(
        PersonalGenreResolution resolution, GenreNormalizationSnapshot? normalization)
    {
        var spellings = new Dictionary<(PersonalGenreTaxonKind, string), string>();
        foreach (var rule in normalization?.Consolidations ?? [])
        {
            if (!rule.Enabled || !rule.PreserveWrittenSpelling) continue;
            var sourceKey = GenreTagAliasNormalizer.ToLookupKey(rule.SourceValue);
            var matches = resolution.Decisions.Any(evidence =>
                evidence.TaxonId == rule.TargetTaxonId
                && evidence.Outcome is "canonical_match" or "alias_match" or "custom_match"
                && (GenreTagAliasNormalizer.ToLookupKey(evidence.RawValue) == sourceKey
                    || string.Equals(evidence.RawValue, rule.WrittenSpelling, StringComparison.Ordinal)));
            if (!matches) continue;
            foreach (var classified in resolution.Classifications.Where(item =>
                         item.TaxonId == rule.TargetTaxonId && !item.UserLocked))
            {
                spellings.TryAdd((classified.Kind, classified.Name), rule.WrittenSpelling);
            }
        }
        return spellings;
    }

    private static void AddValues(
        GenreFieldPlanContext context,
        PersonalGenreTaxonKind field,
        IReadOnlyList<string> values,
        bool format = true)
    {
        foreach (var value in values)
        {
            var output = FormatPlanValue(context, field, value, format);
            if (output is null)
            {
                continue;
            }

            AddPlanValue(context, field, output);
        }
    }

    private static void AddPlanValue(
        GenreFieldPlanContext context,
        PersonalGenreTaxonKind field,
        string output)
    {
        if (!context.Seen.TryGetValue(field, out var keys))
        {
            keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            context.Seen[field] = keys;
            context.Plan[field] = [];
        }

        if (keys.Add(output))
        {
            context.Plan[field].Add(output);
        }
    }

    private static string? FormatPlanValue(
        GenreFieldPlanContext context,
        PersonalGenreTaxonKind field,
        string value,
        bool format)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        if (!format)
        {
            return trimmed;
        }

        var shouldCapitalize = context.CapitalizeGenres
            || field is not (PersonalGenreTaxonKind.Genre or PersonalGenreTaxonKind.Style);
        var output = trimmed;

        // Every known taxonomy value is in the spelling lookup. A shipped
        // spelling is not an explicit preference: only the user's own Original
        // name (or a custom term) must survive the Capitalize genres setting.
        var hasExplicitSpelling = context.SpellingAliases is not null
            && DeezSpoTag.Services.Genre.GenreTermRecognizer.IsUserPreferredSpelling(trimmed, context.SpellingAliases);
        if (hasExplicitSpelling)
        {
            output = context.SpellingAliases![GenreTagAliasNormalizer.ToLookupKey(trimmed)];
        }
        else
        {
            if (context.SpellingConventions is { Count: > 0 })
            {
                output = DeezSpoTag.Services.Genre.GenreSpellingConventions.Apply(output, context.SpellingConventions);
            }

            // Canonicalize the identity first. Capitalizing afterwards changes
            // the display casing of shipped names without undoing the alias
            // correction that turned "RnB/Swing" into "R&B/Swing".
            output = GenreTagAliasNormalizer.NormalizeValue(output, context.SpellingAliases);
            if (shouldCapitalize)
            {
                output = LocalAutoTagRunner.CapitalizeGenre(output);
            }
        }

        if (context.LegacySpellings.TryGetValue((field, trimmed), out var legacySpelling))
        {
            output = legacySpelling;
        }

        if (context.Normalization is not null
            && field is PersonalGenreTaxonKind.Genre or PersonalGenreTaxonKind.Style
            && GenreTagAliasNormalizer.DedupeValues([output], context.Normalization.BlockList).Count == 0)
        {
            return null;
        }

        return output;
    }

    private static bool IsAlternateStyleTag(string? physicalTag, string canonical)
    {
        if (string.IsNullOrWhiteSpace(physicalTag)
            || physicalTag.Equals(canonical, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return StylePhysicalFields.DiscoveryNames(canonical)
            .Any(name => name.Equals(physicalTag, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Re-reads the file and reports any dimension that does not hold what was
    /// meant to be written.
    ///
    /// This is what makes a write failure visible instead of silent. A tag writer
    /// that reports success while a container quietly drops a frame would
    /// otherwise leave the file inconsistent with the recorded resolution, and
    /// the discrepancy would only surface much later.
    /// </summary>
    /// <param name="plan">The intended final values, per dimension.</param>
    /// <param name="options">The enabled-write flags, so a disabled dimension is not reported as missing.</param>
    /// <param name="catalog">The effective catalog used to recognize whole separator-containing terms.</param>
    /// <param name="normalization">The effective alias and atomic-key snapshot used by the terminal writer.</param>
    internal static IReadOnlyList<string> VerifyWrittenFields(
        string path,
        string extension,
        string stylesTagName,
        IReadOnlyDictionary<PersonalGenreTaxonKind, List<string>> plan,
        AutoTagGenreIntelligenceSettings options,
        IReadOnlyCollection<string>? selectedTags = null,
        PersonalGenreResolution? resolution = null,
        PersonalGenreCatalog? catalog = null,
        GenreNormalizationSnapshot? normalization = null)
    {
        var problems = new List<string>();
        GenreSemanticSnapshot actual;
        using (var file = TagLib.File.Create(path))
        {
            // Verification keeps repeated physical values. Classification still
            // collapses them, and a set comparison here would hide Trap, Trap.
            actual = ReadSnapshot(
                file,
                extension,
                stylesTagName,
                catalog,
                normalization,
                keepDuplicateValues: true);
        }

        foreach (var field in new[]
                 {
                     PersonalGenreTaxonKind.Genre,
                     PersonalGenreTaxonKind.Style,
                     PersonalGenreTaxonKind.Mood,
                     PersonalGenreTaxonKind.Context,
                     PersonalGenreTaxonKind.Scene,
                     PersonalGenreTaxonKind.Language
                 })
        {
            if (!IsWriteEnabled(field, options, selectedTags))
            {
                continue;
            }

            var intended = plan.TryGetValue(field, out var planned) ? planned : [];
            var found = actual.Observations
                .Where(item => item.InputField == field)
                .Select(item => item.RawValue)
                .ToList();
            if (field == PersonalGenreTaxonKind.Style)
            {
                found = actual.Observations
                    .Where(item => item.InputField == PersonalGenreTaxonKind.Style
                                   && (string.IsNullOrWhiteSpace(item.PhysicalTag)
                                       || item.PhysicalTag.Equals(stylesTagName, StringComparison.OrdinalIgnoreCase)))
                    .Select(item => item.RawValue)
                    .ToList();
                var leftovers = AlternateStyleLeftovers(actual, stylesTagName, resolution);
                found.AddRange(leftovers);
            }

            var problem = DescribeMismatch(field.ToString(), intended, found);
            if (problem is not null)
            {
                problems.Add(problem);
            }
        }

        return problems;
    }

    private static List<string> AlternateStyleLeftovers(
        GenreSemanticSnapshot actual,
        string canonicalStyleField,
        PersonalGenreResolution? resolution)
    {
        var leftovers = new List<string>();
        foreach (var tag in StylePhysicalFields.DiscoveryNames(canonicalStyleField))
        {
            if (tag.Equals(canonicalStyleField, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var allowed = resolution?.Preserved
                .Where(item => tag.Equals(item.PhysicalTag, StringComparison.OrdinalIgnoreCase))
                .Select(item => item.Value.Trim())
                .ToList() ?? [];
            var present = actual.Observations
                .Where(item => tag.Equals(item.PhysicalTag, StringComparison.OrdinalIgnoreCase))
                .Select(item => item.RawValue.Trim())
                .ToList();
            leftovers.AddRange(Subtract(present, allowed));
        }

        return leftovers;
    }

    /// <summary>
    /// Compares exact spellings after trimming, including case and punctuation.
    /// </summary>
    private static string? DescribeMismatch(string label, IReadOnlyList<string> expected, IReadOnlyList<string> actual)
    {
        var expectedValues = expected.Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value.Trim()).ToList();
        var actualValues = actual.Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value.Trim()).ToList();
        var missing = Subtract(expectedValues, actualValues);
        var unexpected = Subtract(actualValues, expectedValues);
        if (missing.Count == 0 && unexpected.Count == 0)
        {
            return null;
        }

        return label + ":\n"
            + "  expected: [" + string.Join(", ", expectedValues) + "]\n"
            + "  actual: [" + string.Join(", ", actualValues) + "]\n"
            + "  unexpected: [" + string.Join(", ", unexpected) + "]\n"
            + "  missing: [" + string.Join(", ", missing) + "]";
    }

    private static List<string> Subtract(IReadOnlyList<string> source, IReadOnlyList<string> other)
    {
        var remaining = other.ToList();
        var missing = new List<string>();
        foreach (var value in source)
        {
            var index = remaining.FindIndex(candidate =>
                string.Equals(candidate, value, StringComparison.Ordinal));
            if (index < 0)
            {
                missing.Add(value);
            }
            else
            {
                remaining.RemoveAt(index);
            }
        }

        return missing;
    }

    /// <summary>
    /// Whether Genre Intelligence owns writing a dimension.
    ///
    /// Genre, Style and Language follow the run's selected AutoTag tags, because
    /// that is how the user has always chosen which tags AutoTag manages. The
    /// remaining dimensions are written only when explicitly enabled, so a user
    /// who never asked for a SUBSTYLE tag does not start getting one.
    /// </summary>
    internal static bool IsWriteEnabled(
        PersonalGenreTaxonKind field,
        AutoTagGenreIntelligenceSettings options,
        IReadOnlyCollection<string>? selectedTags = null)
        => field switch
        {
            // A null set means the caller holds a plan that was already filtered
            // to the enabled dimensions, so there is nothing left to gate on.
            PersonalGenreTaxonKind.Genre => selectedTags is null || selectedTags.Contains(GenreTag),
            PersonalGenreTaxonKind.Style => selectedTags is null || selectedTags.Contains(StyleTag),
            PersonalGenreTaxonKind.Language => selectedTags is null || selectedTags.Contains(LanguageTag),
            PersonalGenreTaxonKind.Mood => options.WriteMood
                || selectedTags is null
                || selectedTags.Contains("mood"),
            // Substyle is not a write dimension. Style / Sub-genre is Style.
            PersonalGenreTaxonKind.Substyle => false,
            PersonalGenreTaxonKind.Context => options.WriteContext,
            PersonalGenreTaxonKind.Scene => options.WriteScene,
            _ => false
        };

    /// <summary>
    /// Reports which fields would change, so a caller can tell the user what was
    /// corrected rather than silently rewriting a file.
    /// </summary>
    internal static IReadOnlyList<string> DescribeFieldMoves(
        IReadOnlyList<GenreTagObservation> observed,
        IReadOnlyDictionary<PersonalGenreTaxonKind, List<string>> plan)
    {
        var moves = new List<string>();
        foreach (var classification in plan)
        {
            var original = observed
                .Where(item => item.InputField == classification.Key)
                .Select(item => item.RawValue)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (original.Count == 0)
            {
                continue;
            }

            var planned = classification.Value.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var gained = planned.Except(original).ToList();
            var lost = original.Except(planned).ToList();
            if (gained.Count == 0 && lost.Count == 0)
            {
                continue;
            }

            string move;
            if (gained.Count == 0)
            {
                move = $"{classification.Key}: removed {string.Join(", ", lost)}";
            }
            else if (lost.Count == 0)
            {
                move = $"{classification.Key}: added {string.Join(", ", gained)}";
            }
            else
            {
                move = $"{classification.Key}: {string.Join(", ", gained)} replaced {string.Join(", ", lost)}";
            }

            moves.Add(move);
        }

        return moves;
    }

    internal static bool IsSupportedExtension(string extension)
        => extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".flac", StringComparison.OrdinalIgnoreCase)
            || LocalAutoTagRunner.IsMp4Family(extension);
}
