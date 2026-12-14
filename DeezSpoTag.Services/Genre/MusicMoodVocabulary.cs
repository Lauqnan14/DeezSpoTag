namespace DeezSpoTag.Services.Genre;

using System.Globalization;
using System.Text;
using System.Text.Json;
using DeezSpoTag.Core.Utils;

/// <summary>
/// The curated mood vocabulary Genre Intelligence consults alongside the
/// Genre/Style taxonomy. Categories are evidence, not synonyms: two labels in
/// the same category stay two labels, and a multilingual membership does not
/// imply a translation. Membership alone never rewrites a tag; the resolver
/// and Audiomack decide what each membership may do.
/// </summary>
public enum MusicMoodCategory
{
    Mood,
    Atmosphere,
    Activity,
    Theme,
    Descriptor,
    Ambiguous,
    Multilingual
}

public static class MusicMoodVocabulary
{
    public const string Version = "1.0.0";

    private const string ResourceName =
        "DeezSpoTag.Services.Genre.Data.music-mood-vocabulary.json";

    private sealed record VocabularyData(
        string? Version = null,
        IReadOnlyList<string>? Mood = null,
        IReadOnlyList<string>? Atmosphere = null,
        IReadOnlyList<string>? Activity = null,
        IReadOnlyList<string>? Theme = null,
        IReadOnlyList<string>? Descriptor = null,
        IReadOnlyList<string>? Ambiguous = null,
        IReadOnlyList<string>? Multilingual = null,
        IReadOnlyList<string>? AudiomackContext = null,
        // Meloday's descriptor associations (the former standalone moodmap.json).
        // Same single file, separate section: associations are not synonyms and
        // never become taxonomy identities.
        IReadOnlyDictionary<string, IReadOnlyList<string>>? MelodayAssociations = null);

    private sealed class LoadedVocabulary(
        IReadOnlyDictionary<string, HashSet<MusicMoodCategory>> categoriesByKey,
        IReadOnlyDictionary<MusicMoodCategory, IReadOnlyList<string>> labelsByCategory,
        IReadOnlyList<string> audiomackContextLabels,
        IReadOnlySet<string> audiomackContextKeys,
        IReadOnlyDictionary<string, IReadOnlyList<string>> melodayAssociations)
    {
        public IReadOnlyDictionary<string, HashSet<MusicMoodCategory>> CategoriesByKey { get; } = categoriesByKey;
        public IReadOnlyDictionary<MusicMoodCategory, IReadOnlyList<string>> LabelsByCategory { get; } = labelsByCategory;
        public IReadOnlyList<string> AudiomackContextLabels { get; } = audiomackContextLabels;
        public IReadOnlySet<string> AudiomackContextKeys { get; } = audiomackContextKeys;
        public IReadOnlyDictionary<string, IReadOnlyList<string>> MelodayAssociations { get; } = melodayAssociations;
    }

    private static readonly Lazy<LoadedVocabulary> Loaded = new(Load, isThreadSafe: true);

    /// <summary>Every label the vocabulary calls a mood, in shipped order.</summary>
    public static IReadOnlyList<string> MoodLabels => LabelsFor(MusicMoodCategory.Mood);

    /// <summary>Every multilingual mood label, in shipped order.</summary>
    public static IReadOnlyList<string> MultilingualLabels => LabelsFor(MusicMoodCategory.Multilingual);

    /// <summary>
    /// Labels Audiomack has been observed using as mood/context playlist names.
    /// This is caller policy evidence only; it is never applied by default.
    /// </summary>
    public static IReadOnlyList<string> AudiomackContextLabels => Loaded.Value.AudiomackContextLabels;

    public static IReadOnlyList<string> LabelsFor(MusicMoodCategory category)
        => Loaded.Value.LabelsByCategory.TryGetValue(category, out var labels)
            ? labels
            : [];

    /// <summary>All categories a label belongs to. Overlaps are returned, never resolved here.</summary>
    public static IReadOnlyList<MusicMoodCategory> CategoriesFor(string? label)
    {
        var result = new List<MusicMoodCategory>();
        foreach (var key in KeysFor(label))
        {
            if (!Loaded.Value.CategoriesByKey.TryGetValue(key, out var categories))
            {
                continue;
            }

            foreach (var category in categories)
            {
                if (!result.Contains(category))
                {
                    result.Add(category);
                }
            }
        }

        return result;
    }

    public static bool HasCategory(string? label, MusicMoodCategory category)
        => CategoriesFor(label).Contains(category);

    /// <summary>
    /// A label the vocabulary treats as mood evidence: a mood, an atmosphere
    /// descriptor, or a multilingual mood word. Activity, theme and descriptor
    /// memberships are deliberately not mood evidence.
    /// </summary>
    public static bool IsMoodEvidence(string? label)
    {
        var categories = CategoriesFor(label);
        return categories.Contains(MusicMoodCategory.Mood)
            || categories.Contains(MusicMoodCategory.Atmosphere)
            || categories.Contains(MusicMoodCategory.Multilingual);
    }

    /// <summary>
    /// Meloday's descriptor associations from the same single vocabulary file.
    /// Associations link a mood to nearby descriptors for display wording; they
    /// are not synonyms and Genre Intelligence never classifies from them.
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> LoadMelodayAssociations()
        => Loaded.Value.MelodayAssociations;

    /// <summary>Whether Audiomack may, by explicit caller policy, route this label to Mood.</summary>
    public static bool IsAudiomackContextLabel(string? label)
        => KeysFor(label).Any(key => Loaded.Value.AudiomackContextKeys.Contains(key));

    private static IEnumerable<string> KeysFor(string? label)
    {
        if (string.IsNullOrWhiteSpace(label))
        {
            yield break;
        }

        var key = GenreTagAliasNormalizer.ToLookupKey(label);
        if (key.Length > 0)
        {
            yield return key;
        }

        var folded = GenreTagAliasNormalizer.ToLookupKey(StripDiacritics(label));
        if (folded.Length > 0 && !string.Equals(folded, key, StringComparison.Ordinal))
        {
            yield return folded;
        }
    }

    private static string StripDiacritics(string value)
    {
        var decomposed = value.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (var character in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark)
            {
                builder.Append(character);
            }
        }

        return builder.ToString().Normalize(NormalizationForm.FormC);
    }

    private static LoadedVocabulary Load()
    {
        using var stream = typeof(MusicMoodVocabulary).Assembly
            .GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException(
                "The build must embed DeezSpoTag.Services/Genre/Data/music-mood-vocabulary.json.");
        using var document = JsonDocument.Parse(stream);
        var data = JsonSerializer.Deserialize<VocabularyData>(
            document.RootElement.GetRawText(),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException("The embedded music mood vocabulary is empty.");

        var labelsByCategory = new Dictionary<MusicMoodCategory, IReadOnlyList<string>>
        {
            [MusicMoodCategory.Mood] = data.Mood ?? [],
            [MusicMoodCategory.Atmosphere] = data.Atmosphere ?? [],
            [MusicMoodCategory.Activity] = data.Activity ?? [],
            [MusicMoodCategory.Theme] = data.Theme ?? [],
            [MusicMoodCategory.Descriptor] = data.Descriptor ?? [],
            [MusicMoodCategory.Ambiguous] = data.Ambiguous ?? [],
            [MusicMoodCategory.Multilingual] = data.Multilingual ?? []
        };

        var categoriesByKey = new Dictionary<string, HashSet<MusicMoodCategory>>(StringComparer.Ordinal);
        foreach (var (category, labels) in labelsByCategory)
        {
            foreach (var label in labels)
            {
                foreach (var key in KeysFor(label))
                {
                    if (!categoriesByKey.TryGetValue(key, out var categories))
                    {
                        categories = [];
                        categoriesByKey[key] = categories;
                    }

                    categories.Add(category);
                }
            }
        }

        var audiomackContextLabels = data.AudiomackContext ?? [];
        var audiomackContextKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var label in audiomackContextLabels)
        {
            foreach (var key in KeysFor(label))
            {
                audiomackContextKeys.Add(key);
            }
        }

        var melodayAssociations = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (mood, descriptors) in data.MelodayAssociations
                     ?? new Dictionary<string, IReadOnlyList<string>>())
        {
            melodayAssociations[mood] = descriptors ?? [];
        }

        return new LoadedVocabulary(
            categoriesByKey, labelsByCategory, audiomackContextLabels, audiomackContextKeys, melodayAssociations);
    }
}
