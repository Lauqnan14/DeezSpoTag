using DeezSpoTag.Services.Genre;

namespace DeezSpoTag.Web.Services.Audiomack;

/// <summary>
/// Shared Audiomack genre/style/mood rules for AutoTag and Vibe.
/// Audiomack's <c>genre</c> field is a catalog bucket that can be a non-music
/// content type (Audiobook, Podcast). Music identity lives in <c>subgenres</c>,
/// typed <c>tags[].type</c>, and the public-page <c>tagdisplay</c> list.
/// Location chips in <c>tagdisplay</c> use <c>-&gt;</c> and are never music tags.
/// </summary>
internal static class AudiomackTaxonomy
{
    private static readonly HashSet<string> NonMusicValues = new(StringComparer.OrdinalIgnoreCase)
    {
        "audiobook",
        "audiobooks",
        "podcast",
        "podcasts",
        "spoken word",
        "spoken-word",
        "spokenword",
        "radio",
        "interview",
        "interviews",
        "talk",
        "talk show",
        "talkshow"
    };

    internal static bool IsNonMusicValue(string? value)
    {
        var key = NormalizeKey(value);
        return key.Length > 0 && NonMusicValues.Contains(key);
    }

    internal static bool IsLocationTag(string? value)
        => !string.IsNullOrWhiteSpace(value) && value.Contains("->", StringComparison.Ordinal);

    // Untyped display/user tags carry no type in Audiomack's payloads, so they
    // are classified against the shared mood vocabulary and the live
    // Genre/Style taxonomy instead of a provider-local word list. A value the
    // taxonomy knows as Genre/Style stays musical; a value only the mood
    // vocabulary knows becomes Mood evidence; activity, theme and descriptor
    // labels are neither. Truly unknown values keep their existing musical
    // handling downstream (Genre Intelligence flags them where they land).

    /// <summary>
    /// True when the candidate is a non-music catalog row (audiobook/podcast)
    /// with no music styles to salvage. AutoTag skips these the same way Boomplay
    /// skips unusable tracks.
    /// </summary>
    internal static bool IsNonMusicCandidate(AudiomackSongCandidate song)
    {
        if (IsNonMusicValue(song.ContentType))
        {
            return true;
        }

        return IsNonMusicValue(song.Genre) && CollectStyles(song).Count == 0;
    }

    internal static IReadOnlyList<string> CollectGenres(
        AudiomackSongCandidate song,
        bool promoteStylesWhenEmpty = false,
        bool titleCase = false)
    {
        var genres = new List<string>();
        AddUnique(genres, song.Genre, titleCase, allowNonMusic: false);
        if (song.TypedTags is { Count: > 0 })
        {
            foreach (var (name, type) in song.TypedTags)
            {
                if (string.Equals(type, "genre", StringComparison.OrdinalIgnoreCase))
                {
                    AddUnique(genres, name, titleCase, allowNonMusic: false);
                }
            }
        }

        if (promoteStylesWhenEmpty && genres.Count == 0)
        {
            foreach (var style in CollectStyles(song, titleCase))
            {
                AddUnique(genres, style, titleCase: false, allowNonMusic: false);
            }
        }

        return genres;
    }

    internal static IReadOnlyList<string> CollectStyles(
        AudiomackSongCandidate song,
        bool titleCase = false)
    {
        // A mood Audiomack declared explicitly is Mood evidence, not a second
        // musical style. An untyped display/user tag repeating that exact value
        // is the same evidence and must not also become Style. Only exact
        // normalized equality is used: a real style whose wording resembles a
        // mood stays style evidence, and untyped values the provider did not
        // classify remain under the taxonomy and preservation settings
        // downstream.
        var explicitMoodKeys = CollectExplicitMoodKeys(song);
        var typedMusicalKeys = CollectAuthoritativeMusicalKeys(song);
        var styles = new List<string>();
        foreach (var value in song.Subgenres)
        {
            // An explicitly declared mood wins for this exact label; distinct
            // musical subgenres in the same list are preserved.
            if (explicitMoodKeys.Contains(NormalizeKey(value)))
            {
                continue;
            }

            AddUnique(styles, value, titleCase, allowNonMusic: false);
        }

        if (song.TypedTags is { Count: > 0 })
        {
            foreach (var (name, type) in song.TypedTags)
            {
                if (string.Equals(type, "subgenre", StringComparison.OrdinalIgnoreCase)
                    && !explicitMoodKeys.Contains(NormalizeKey(name)))
                {
                    AddUnique(styles, name, titleCase, allowNonMusic: false);
                }
            }
        }

        var displayTags = song.TagDisplay;
        if (displayTags.Count > 0)
        {
            foreach (var value in displayTags)
            {
                if (IsLocationTag(value) || explicitMoodKeys.Contains(NormalizeKey(value))
                    || ShouldInferMood(value, explicitMoodKeys, typedMusicalKeys)
                    || IsNonMusicalVocabularyTag(value, typedMusicalKeys)
                    || IsUnresolvedContextualLabel(value, typedMusicalKeys))
                {
                    continue;
                }

                AddUnique(styles, value, titleCase, allowNonMusic: false);
            }

            return styles;
        }

        foreach (var value in song.UserTags)
        {
            if (IsLocationTag(value) || LooksLikeMashedLocation(value)
                || explicitMoodKeys.Contains(NormalizeKey(value))
                || ShouldInferMood(value, explicitMoodKeys, typedMusicalKeys)
                || IsNonMusicalVocabularyTag(value, typedMusicalKeys)
                || IsUnresolvedContextualLabel(value, typedMusicalKeys))
            {
                continue;
            }

            AddUnique(styles, value, titleCase, allowNonMusic: false);
        }

        return styles;
    }

    internal static IReadOnlyList<string> CollectMoods(
        AudiomackSongCandidate song,
        bool titleCase = false,
        bool includeContextMoods = false)
    {
        var moods = new List<string>();
        var explicitMoodKeys = CollectExplicitMoodKeys(song);
        var typedMusicalKeys = CollectAuthoritativeMusicalKeys(song);

        // Authoritative sources are unioned independently: a singular Mood is not
        // discarded just because the payload also carries a plural Moods list.
        AddUnique(moods, song.Mood, titleCase, allowNonMusic: false);
        foreach (var value in song.Moods)
        {
            AddUnique(moods, value, titleCase, allowNonMusic: false);
        }

        if (song.TypedTags is { Count: > 0 })
        {
            foreach (var (name, type) in song.TypedTags)
            {
                if (string.Equals(type, "mood", StringComparison.OrdinalIgnoreCase))
                {
                    AddUnique(moods, name, titleCase, allowNonMusic: false);
                }
            }
        }

        // Bounded untyped inference only fills Mood. It must never make a partial
        // detail response look authoritatively hydrated (see HasExplicitMoodEvidence).
        var untypedTags = song.TagDisplay.Count > 0 ? song.TagDisplay : song.UserTags;
        foreach (var value in untypedTags)
        {
            if (ShouldInferMood(value, explicitMoodKeys, typedMusicalKeys)
                || (includeContextMoods
                    && !typedMusicalKeys.Contains(NormalizeKey(value))
                    && !IsCatalogMusical(value)
                    && (HasCategory(value, MusicMoodCategory.Activity)
                        || HasCategory(value, MusicMoodCategory.Atmosphere))
                    && MusicMoodVocabulary.IsAudiomackContextLabel(value)))
            {
                AddUnique(moods, value, titleCase, allowNonMusic: false);
            }
        }

        return moods;
    }

    /// <summary>
    /// The untyped display/user tags exactly as Audiomack presented them
    /// (display preferred, locations and mashed user slugs excluded). These
    /// stay available as raw evidence for analysis surfaces without ever
    /// being forced into Style or Mood.
    /// </summary>
    internal static IReadOnlyList<string> CollectUntypedTags(
        AudiomackSongCandidate song,
        bool titleCase = false)
    {
        var tags = new List<string>();
        var useDisplay = song.TagDisplay.Count > 0;
        foreach (var value in useDisplay ? song.TagDisplay : song.UserTags)
        {
            if (IsLocationTag(value) || (!useDisplay && LooksLikeMashedLocation(value)))
            {
                continue;
            }

            AddUnique(tags, value, titleCase, allowNonMusic: false);
        }

        return tags;
    }

    /// <summary>
    /// Inspirational is both a Christian-repertoire Style and a mood meaning.
    /// An untyped flattened label carries no source meaning, so it stays
    /// unresolved here (raw evidence only) rather than being guessed into
    /// either dimension. Typed musical evidence still wins via the typed
    /// loops above; explicit mood evidence wins via the explicit mood keys.
    /// </summary>
    private static bool IsUnresolvedContextualLabel(string? value, HashSet<string> typedMusicalKeys)
        => string.Equals(NormalizeKey(value), "inspirational", StringComparison.OrdinalIgnoreCase)
            && !typedMusicalKeys.Contains(NormalizeKey(value));

    private static bool HasCategory(string? value, MusicMoodCategory category)
        => MusicMoodVocabulary.CategoriesFor(value).Contains(category);

    /// <summary>Whether the live Genre/Style taxonomy knows this value as music.</summary>
    private static bool IsCatalogMusical(string? value)
        => PersonalGenreCatalog.Default.LookupLabel(value).Candidates
            .Any(item => item.Kind is PersonalGenreTaxonKind.Genre or PersonalGenreTaxonKind.Style);

    /// <summary>
    /// Activity, theme and descriptor labels the mood vocabulary knows but
    /// neither Audiomack typed as musical nor the taxonomy knows as music.
    /// They are evidence of use/context, never Style or Mood by default.
    /// </summary>
    private static bool IsNonMusicalVocabularyTag(string? value, HashSet<string> typedMusicalKeys)
    {
        if (typedMusicalKeys.Contains(NormalizeKey(value)) || IsCatalogMusical(value))
        {
            return false;
        }

        var categories = MusicMoodVocabulary.CategoriesFor(value);
        return categories.Contains(MusicMoodCategory.Activity)
            || categories.Contains(MusicMoodCategory.Theme)
            || categories.Contains(MusicMoodCategory.Descriptor);
    }

    internal static bool HasPageTaxonomy(AudiomackSongCandidate song)
        => !string.IsNullOrWhiteSpace(song.Genre)
           && !IsNonMusicValue(song.Genre)
           && CollectStyles(song).Count > 0;

    /// <summary>
    /// True only when the provider declared mood evidence itself (singular Mood,
    /// plural Moods or typed mood tags). Inferred untyped labels must never be
    /// treated as proof that a partial response is complete.
    /// </summary>
    internal static bool HasExplicitMoodEvidence(AudiomackSongCandidate song)
        => CollectExplicitMoodKeys(song).Count > 0;

    /// <summary>
    /// Guarded enrichment: a richer payload may only fill missing fields when it
    /// proves it belongs to the same verified recording. On rejection no field
    /// changes and the caller keeps <paramref name="current"/> intact.
    /// </summary>
    internal static bool TryMerge(
        AudiomackSongCandidate current,
        AudiomackSongCandidate richer,
        out AudiomackSongCandidate merged,
        out string? rejectionReason)
    {
        if (!AudiomackIdNormalizer.IsSameSong(current, richer, out rejectionReason))
        {
            merged = current;
            return false;
        }

        merged = MergeVerified(current, richer);
        rejectionReason = null;
        return true;
    }

    private static AudiomackSongCandidate MergeVerified(AudiomackSongCandidate current, AudiomackSongCandidate richer)
    {
        var genre = current.Genre;
        if (IsNonMusicValue(genre) && !IsNonMusicValue(richer.Genre) && !string.IsNullOrWhiteSpace(richer.Genre))
        {
            genre = richer.Genre;
        }
        else if (string.IsNullOrWhiteSpace(genre))
        {
            genre = richer.Genre;
        }

        return current with
        {
            Id = FirstNonEmpty(current.Id, richer.Id),
            Title = FirstNonEmpty(current.Title, richer.Title),
            Artist = FirstNonEmpty(current.Artist, richer.Artist),
            Album = FirstNonEmpty(current.Album, richer.Album),
            Genre = genre,
            Mood = FirstNonEmpty(current.Mood, richer.Mood),
            Isrc = FirstNonEmpty(current.Isrc, richer.Isrc),
            Label = FirstNonEmpty(current.Label, richer.Label),
            DurationSeconds = current.DurationSeconds ?? richer.DurationSeconds,
            ArtworkUrl = FirstNonEmpty(current.ArtworkUrl, richer.ArtworkUrl),
            ReleasedDate = FirstNonEmpty(current.ReleasedDate, richer.ReleasedDate),
            Url = FirstNonEmpty(current.Url, richer.Url),
            UrlSlug = FirstNonEmpty(current.UrlSlug, richer.UrlSlug),
            ArtistSlug = FirstNonEmpty(current.ArtistSlug, richer.ArtistSlug),
            UploaderName = FirstNonEmpty(current.UploaderName, richer.UploaderName),
            AlbumId = FirstNonEmpty(current.AlbumId, richer.AlbumId),
            UploaderId = FirstNonEmpty(current.UploaderId, richer.UploaderId),
            Upc = FirstNonEmpty(current.Upc, richer.Upc),
            Explicit = FirstNonEmpty(current.Explicit, richer.Explicit),
            Featuring = FirstNonEmpty(current.Featuring, richer.Featuring),
            ContentType = FirstNonEmpty(current.ContentType, richer.ContentType),
            Subgenres = Union(current.Subgenres, richer.Subgenres),
            Moods = Union(current.Moods, richer.Moods),
            UserTags = Union(current.UserTags, richer.UserTags),
            TagDisplay = Union(current.TagDisplay, richer.TagDisplay),
            Artists = Union(current.Artists, richer.Artists),
            TypedTags = MergeTypedTags(current.TypedTags, richer.TypedTags)
        };
    }

    internal static string ToDisplayName(string? value)
    {
        var trimmed = value?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        var words = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < words.Length; i++)
        {
            var chars = words[i].ToCharArray();
            if (chars.Length == 0)
            {
                continue;
            }

            chars[0] = char.ToUpperInvariant(chars[0]);
            for (var c = 1; c < chars.Length; c++)
            {
                if (chars[c - 1] == '&' && char.IsLetter(chars[c]))
                {
                    chars[c] = char.ToUpperInvariant(chars[c]);
                }
            }

            words[i] = new string(chars);
        }

        return string.Join(' ', words);
    }

    private static void AddUnique(List<string> target, string? raw, bool titleCase, bool allowNonMusic)
    {
        var trimmed = raw?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || IsLocationTag(trimmed))
        {
            return;
        }

        if (!allowNonMusic && IsNonMusicValue(trimmed))
        {
            return;
        }

        var display = titleCase ? ToDisplayName(trimmed) : trimmed;
        if (display.Length == 0)
        {
            return;
        }

        if (target.Any(existing => string.Equals(existing, display, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        target.Add(display);
    }

    private static HashSet<string> CollectExplicitMoodKeys(AudiomackSongCandidate song)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddMoodKey(keys, song.Mood);
        foreach (var value in song.Moods)
        {
            AddMoodKey(keys, value);
        }

        if (song.TypedTags is { Count: > 0 })
        {
            foreach (var (name, type) in song.TypedTags)
            {
                if (string.Equals(type, "mood", StringComparison.OrdinalIgnoreCase))
                {
                    AddMoodKey(keys, name);
                }
            }
        }

        return keys;
    }

    private static void AddMoodKey(HashSet<string> keys, string? value)
    {
        var key = NormalizeKey(value);
        if (key.Length > 0)
        {
            keys.Add(key);
        }
    }

    /// <summary>
    /// Musical labels Audiomack declared through a typed field or the subgenres
    /// list. An explicit typed musical label outranks the same label inferred from
    /// an untyped display/user duplicate.
    /// </summary>
    private static HashSet<string> CollectAuthoritativeMusicalKeys(AudiomackSongCandidate song)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddKey(keys, song.Genre);
        foreach (var value in song.Subgenres)
        {
            AddKey(keys, value);
        }

        if (song.TypedTags is { Count: > 0 })
        {
            foreach (var (name, type) in song.TypedTags)
            {
                if (string.Equals(type, "subgenre", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(type, "genre", StringComparison.OrdinalIgnoreCase))
                {
                    AddKey(keys, name);
                }
            }
        }

        return keys;
    }

    private static void AddKey(HashSet<string> keys, string? value)
    {
        var key = NormalizeKey(value);
        if (key.Length > 0)
        {
            keys.Add(key);
        }
    }

    private static bool ShouldInferMood(
        string? value,
        HashSet<string> explicitMoodKeys,
        HashSet<string> typedMusicalKeys)
    {
        var key = NormalizeKey(value);
        if (key.Length == 0)
        {
            return false;
        }

        // An explicit mood is authoritative even when the same label also appears
        // as a typed subgenre; otherwise the typed musical label wins.
        if (explicitMoodKeys.Contains(key))
        {
            return true;
        }

        if (typedMusicalKeys.Contains(key) || IsCatalogMusical(value))
        {
            return false;
        }

        // Exact vocabulary membership only: "Happy Hardcore" is not "Happy",
        // and a mood word the taxonomy also knows as music stays musical
        // evidence here (Genre Intelligence applies the overlap preference).
        return MusicMoodVocabulary.IsMoodEvidence(value);
    }

    private static bool LooksLikeMashedLocation(string value)
    {
        var compact = NormalizeKey(value);
        return compact.Length > 20 && !value.Contains(' ', StringComparison.Ordinal);
    }

    private static string NormalizeKey(string? value)
        => string.Join(' ', (value ?? string.Empty).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries));

    private static string? FirstNonEmpty(string? left, string? right)
        => string.IsNullOrWhiteSpace(left) ? (string.IsNullOrWhiteSpace(right) ? left : right) : left;

    private static IReadOnlyList<string> Union(IReadOnlyList<string> left, IReadOnlyList<string> right)
    {
        if (right.Count == 0)
        {
            return left;
        }

        if (left.Count == 0)
        {
            return right;
        }

        var merged = new List<string>(left);
        foreach (var value in right)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            if (merged.Any(existing => string.Equals(existing, value, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            merged.Add(value.Trim());
        }

        return merged;
    }

    private static IReadOnlyList<(string Name, string? Type)>? MergeTypedTags(
        IReadOnlyList<(string Name, string? Type)>? left,
        IReadOnlyList<(string Name, string? Type)>? right)
    {
        if (right is not { Count: > 0 })
        {
            return left;
        }

        if (left is not { Count: > 0 })
        {
            return right;
        }

        var merged = new List<(string Name, string? Type)>(left);
        foreach (var tag in right)
        {
            if (merged.Any(existing =>
                    string.Equals(existing.Name, tag.Name, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(existing.Type, tag.Type, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            merged.Add(tag);
        }

        return merged;
    }
}
