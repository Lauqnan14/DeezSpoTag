namespace DeezSpoTag.Services.Genre;

using System.Text.RegularExpressions;
using DeezSpoTag.Core.Utils;

/// <summary>A safe split of a combined value into known musical terms.</summary>
public sealed record GenreCompositeSplit(
    string Signature,
    IReadOnlyList<string> Parts,
    IReadOnlyList<string> TaxonIds,
    IReadOnlyList<string> SourceValues,
    IReadOnlyList<string> TriggerReasons);

/// <summary>
/// Detects combined genre values such as Soul &amp; Funk, Soul and Funk and
/// Soul/Funk. Ampersand and slash are the primary triggers; the word "and" is
/// considered when the parts are established taxonomy terms. Separate identities
/// and parent-genre relationships confirm the proposal. A whole value that is
/// already a known term is atomic and is never split; this protects R&amp;B and
/// Rhythm and Blues.
/// </summary>
public static class GenreCompositeDetector
{
    // The shipped trigger set. TryDetect keeps its all-parts-known contract; the
    // review path below asks for a weaker "at least one identity" answer and may
    // add ":" when the user configured it.
    private static readonly char[][] SeparatorGroups =
    [
        ['/', '\\'], ['&']
    ];

    public static bool TryDetect(
        string? rawValue,
        PersonalGenreCatalog catalog,
        GenreNormalizationSnapshot? normalization,
        out GenreCompositeSplit split)
    {
        split = null!;
        var raw = (rawValue ?? string.Empty).Trim();
        if (raw.Length == 0
            || GenreTermRecognizer.IsWholeValueRecognized(raw, catalog, normalization))
        {
            return false;
        }

        // TryDetect deliberately does not segment comma/semicolon lists: those
        // are container encodings handled by the tokenizer, not composites for
        // a user decision. SplitIntoPieces (review/auto-split) does segment
        // them so blocked pieces inside a list are still caught there.
        var pieces = new List<string>();
        SplitAtomicAware(raw, catalog, normalization, SeparatorGroups, pieces, depth: 0);
        var resolved = new List<(string Part, PersonalGenreTaxon Taxon)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var piece in pieces)
        {
            if (!catalog.TryMatch(piece, out var taxon)
                || taxon.Kind is not (PersonalGenreTaxonKind.Genre or PersonalGenreTaxonKind.Style)
                || !seen.Add(taxon.Id))
            {
                return false;
            }
            resolved.Add((piece, taxon));
        }

        if (resolved.Count < 2)
        {
            return false;
        }

        var ids = resolved.Select(item => item.Taxon.Id).OrderBy(id => id, StringComparer.OrdinalIgnoreCase).ToArray();
        var reasons = new List<string>();
        if (raw.IndexOfAny(['/', '\\', '&']) >= 0)
        {
            reasons.Add("separator");
        }
        if (Regex.IsMatch(raw, @"\s+\band\b\s+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        {
            reasons.Add("and");
        }
        if (resolved.Count > 1)
        {
            reasons.Add("taxonomy");
        }
        var parentIds = catalog.Taxa
            .SelectMany(taxon => taxon.ParentIds ?? [])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (resolved.Count > 1 && resolved.All(item => parentIds.Contains(item.Taxon.Id)))
        {
            reasons.Add("parents");
        }

        split = new GenreCompositeSplit(
            string.Join("|", ids),
            resolved.Select(item => item.Taxon.Name).ToArray(),
            ids,
            [raw],
            reasons);
        return true;
    }

    /// <summary>
    /// Offers a value for component-by-component review. Unlike
    /// <see cref="TryDetect"/>, one recognised component is enough: the others are
    /// shown as unresolved instead of suppressing the split. Whole recognised
    /// values stay atomic, and a recognised name that contains a separator (R&amp;B)
    /// remains one component.
    /// </summary>
    public static bool TrySplitForReview(
        string? rawValue,
        PersonalGenreCatalog catalog,
        GenreNormalizationSnapshot? normalization,
        IReadOnlyList<char> separators,
        out IReadOnlyList<PersonalGenreReviewComponent> components)
    {
        components = [];
        var raw = (rawValue ?? string.Empty).Trim();
        if (raw.Length == 0
            || GenreTermRecognizer.IsWholeValueRecognized(raw, catalog, normalization))
        {
            return false;
        }

        return TryBuildReviewComponents(
            raw, catalog, normalization, separators, skipRootWholeTermGuard: false, out components);
    }

    /// <summary>
    /// Offers an explicitly selected taxonomy row for component review. The
    /// selected source may itself be one recognised term ("Funk / Soul"), so
    /// this explicit decision skips the root whole-term guard only. Recursive
    /// components keep the atomic-aware recognition that protects R&amp;B.
    /// </summary>
    public static bool TrySplitTaxonomyValueForReview(
        string? rawValue,
        PersonalGenreCatalog catalog,
        GenreNormalizationSnapshot? normalization,
        IReadOnlyList<char> separators,
        out IReadOnlyList<PersonalGenreReviewComponent> components)
    {
        components = [];
        var raw = (rawValue ?? string.Empty).Trim();
        if (raw.Length == 0)
        {
            return false;
        }

        return TryBuildReviewComponents(
            raw, catalog, normalization, separators, skipRootWholeTermGuard: true, out components);
    }

    private static bool TryBuildReviewComponents(
        string raw,
        PersonalGenreCatalog catalog,
        GenreNormalizationSnapshot? normalization,
        IReadOnlyList<char> separators,
        bool skipRootWholeTermGuard,
        out IReadOnlyList<PersonalGenreReviewComponent> components)
    {
        components = [];
        var groups = BuildReviewSeparatorGroups(separators);
        if (groups.Count == 0)
        {
            return false;
        }

        var pieces = SplitIntoPieces(raw, catalog, normalization, groups, skipRootWholeTermGuard);
        if (pieces.Count < 2)
        {
            return false;
        }

        var blockedKeys = BlockedKeys(normalization);
        var result = new List<PersonalGenreReviewComponent>(pieces.Count);
        foreach (var piece in pieces)
        {
            var (taxon, matchedBy) = MatchComponent(piece, catalog, normalization);
            result.Add(taxon is null
                ? new PersonalGenreReviewComponent(piece, null, null, null, null, false,
                    IsBlockedIdentity(piece, null, blockedKeys))
                : new PersonalGenreReviewComponent(
                    piece,
                    taxon.Id,
                    taxon.Name,
                    taxon.Kind.ToString(),
                    matchedBy,
                    GenreTagAliasNormalizer.ContainsCompositeSeparator(piece),
                    IsBlockedIdentity(piece, taxon, blockedKeys)));
        }

        if (!result.Any(component => component.Resolved))
        {
            return false;
        }

        components = result;
        return true;
    }

    /// <summary>
    /// Separates a composite value for Auto-Split. The splitter is the
    /// separator: pieces are judged whole, never carved up word by word,
    /// because a space-separated phrase may genuinely be one combined
    /// Genre/Style name ("International Rap", "African Dancehall") whose
    /// handling is the user's decision. A piece is only known when the whole
    /// piece matches exactly one Genre/Style taxon (or an alias-map canonical
    /// that does); ambiguous labels stay unknown. The whole value must not
    /// already be one recognised term. Pieces carry the expanded blocklist
    /// verdict so a blocked piece can be omitted instead of applied.
    /// </summary>
    public static bool TryAutoSplitKnownTags(
        string? rawValue,
        PersonalGenreCatalog catalog,
        GenreNormalizationSnapshot? normalization,
        IReadOnlyList<char> separators,
        out IReadOnlyList<PersonalGenreReviewComponent> pieces)
    {
        pieces = [];
        var raw = (rawValue ?? string.Empty).Trim();
        if (raw.Length == 0
            || GenreTermRecognizer.IsWholeValueRecognized(raw, catalog, normalization))
        {
            return false;
        }

        var groups = BuildReviewSeparatorGroups(separators);
        if (groups.Count == 0)
        {
            return false;
        }

        var separatorPieces = SplitIntoPieces(raw, catalog, normalization, groups);
        if (separatorPieces.Count == 0)
        {
            return false;
        }

        var blockedKeys = BlockedKeys(normalization);
        var result = new List<PersonalGenreReviewComponent>();

        PersonalGenreReviewComponent ComponentFor(string text, PersonalGenreTaxon? taxon, string? matchedBy)
            => taxon is null
                ? new PersonalGenreReviewComponent(text, null, null, null, null, false,
                    IsBlockedIdentity(text, null, blockedKeys))
                : new PersonalGenreReviewComponent(
                    text,
                    taxon.Id,
                    taxon.Name,
                    taxon.Kind.ToString(),
                    matchedBy,
                    GenreTagAliasNormalizer.ContainsCompositeSeparator(text),
                    IsBlockedIdentity(text, taxon, blockedKeys));

        foreach (var piece in separatorPieces)
        {
            // Judged whole: a recognised piece may still be unresolved when it
            // is only recognised as blocked/atomic (e.g. "World"), which the
            // Blocked flag on its component records.
            var (wholeTaxon, wholeMatchedBy) = MatchComponent(piece, catalog, normalization);
            result.Add(ComponentFor(piece, wholeTaxon, wholeMatchedBy));
        }

        if (result.Count < 2 || !result.Any(component => component.Resolved || component.Blocked))
        {
            return false;
        }

        pieces = result;
        return true;
    }

    /// <summary>
    /// Cuts a value first on container list separators (comma/semicolon, via
    /// the shared tokenizer so atomic comma-containing names stay whole),
    /// then on the configured composite separators inside each segment.
    /// List separators are how multiple values arrive in one string, so they
    /// must never survive into a written tag or hide a blocked piece (e.g.
    /// "Country, Folk, World, &amp; Country, Folk") inside a larger phrase.
    /// </summary>
    private static List<string> SplitIntoPieces(
        string raw,
        PersonalGenreCatalog catalog,
        GenreNormalizationSnapshot? normalization,
        IReadOnlyList<char[]> groups,
        bool skipRootWholeTermGuard = false)
    {
        var pieces = new List<string>();
        var segments = GenreValueTokenizer.Tokenize(
            raw,
            extension: null,
            normalizationEnabled: true,
            // A value containing a list separator is never one atomic term at
            // this stage: lookup keys strip punctuation, so without this guard
            // "Country, Folk" falsely matches the "country folk" Style term
            // and a blocked piece hides inside a comma list.
            value => !value.Contains(',')
                && !value.Contains(';')
                && GenreTermRecognizer.IsWholeValueRecognized(value, catalog, normalization));
        var separatorChars = groups.SelectMany(group => group).Distinct().ToArray();
        // The explicit-source bypass belongs to the selected source as a whole.
        // Once the tokenizer produced several list segments, each segment is an
        // ordinary value again: "R&B, Soul" must keep R&B atomic instead of
        // carving its first segment into "R" and "B".
        var skipRootGuard = skipRootWholeTermGuard && segments.Count == 1;
        foreach (var segment in segments)
        {
            var segmentPieces = new List<string>();
            SplitAtomicAware(
                segment, catalog, normalization, groups, segmentPieces, depth: 0,
                skipRootGuard);
            foreach (var piece in segmentPieces)
            {
                // A leading separator (the "&" starting a list tail such as
                // "& Country") belongs to the previous piece's join, not to
                // this tag name.
                var trimmed = piece.Trim().TrimStart(separatorChars).Trim();
                if (trimmed.Length > 0) pieces.Add(trimmed);
            }
        }

        return pieces;
    }

    private static HashSet<string> BlockedKeys(GenreNormalizationSnapshot? normalization)
        => (normalization?.BlockList ?? GenreTagAliasNormalizer.DefaultBlockedGenres)
            .Select(GenreTagAliasNormalizer.ToLookupKey)
            .Where(key => key.Length > 0)
            .ToHashSet(StringComparer.Ordinal);

    private static bool IsBlockedIdentity(
        string raw,
        PersonalGenreTaxon? taxon,
        IReadOnlySet<string> blockedKeys)
    {
        if (blockedKeys.Count == 0)
        {
            return false;
        }

        if (blockedKeys.Contains(GenreTagAliasNormalizer.ToLookupKey(raw)))
        {
            return true;
        }

        if (taxon is null)
        {
            return false;
        }

        return blockedKeys.Contains(GenreTagAliasNormalizer.ToLookupKey(taxon.Id))
               || blockedKeys.Contains(GenreTagAliasNormalizer.ToLookupKey(taxon.Name))
               || (taxon.Aliases ?? []).Any(alias =>
                   blockedKeys.Contains(GenreTagAliasNormalizer.ToLookupKey(alias)));
    }

    /// <summary>
    /// Slash and backslash stay in one group so either can end a piece; ampersand
    /// and colon are separate groups. Colon only appears when the user configured
    /// it, never as a hidden shipped default.
    /// </summary>
    public static IReadOnlyList<char[]> BuildReviewSeparatorGroups(IReadOnlyList<char> separators)
    {
        var groups = new List<char[]>();
        if (separators.Contains('/') || separators.Contains('\\'))
        {
            groups.Add(['/', '\\']);
        }
        if (separators.Contains('&'))
        {
            groups.Add(['&']);
        }
        if (separators.Contains(':'))
        {
            groups.Add([':']);
        }
        return groups;
    }

    private static (PersonalGenreTaxon? Taxon, string? MatchedBy) MatchComponent(
        string piece,
        PersonalGenreCatalog catalog,
        GenreNormalizationSnapshot? normalization)
    {
        if (catalog.TryMatch(piece, out var taxon)
            && taxon.Kind is (PersonalGenreTaxonKind.Genre or PersonalGenreTaxonKind.Style))
        {
            return (taxon, "canonical name");
        }

        var key = GenreTagAliasNormalizer.ToLookupKey(piece);
        if (key.Length > 0
            && normalization?.AliasMap.TryGetValue(key, out var canonical) == true
            && !string.IsNullOrWhiteSpace(canonical)
            && catalog.TryMatch(canonical, out taxon)
            && taxon.Kind is (PersonalGenreTaxonKind.Genre or PersonalGenreTaxonKind.Style))
        {
            return (taxon, "alias “" + canonical + "”");
        }

        return (null, null);
    }

    private static void SplitAtomicAware(
        string value,
        PersonalGenreCatalog catalog,
        GenreNormalizationSnapshot? normalization,
        IReadOnlyList<char[]> separatorGroups,
        List<string> output,
        int depth,
        bool skipRootWholeTermGuard = false)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0)
        {
            return;
        }
        // An explicit taxonomy-row review may split a source that is itself one
        // known term. Only the root is exempt; recursive components keep the
        // atomic-aware recognition that protects R&B.
        if (depth > 8
            || (!(skipRootWholeTermGuard && depth == 0)
                && GenreTermRecognizer.IsWholeValueRecognized(trimmed, catalog, normalization)))
        {
            output.Add(trimmed);
            return;
        }

        foreach (var separators in separatorGroups)
        {
            if (trimmed.IndexOfAny(separators) < 0)
            {
                continue;
            }
            // Choose the occurrence whose left side is a recognized term. The
            // first ampersand in "R&B & Soul" would produce "R"; the second
            // keeps the atomic "R&B" and yields "Soul".
            var index = FindSplitIndex(trimmed, separators, catalog, normalization);
            if (index < 0)
            {
                continue;
            }
            SplitAtomicAware(trimmed[..index], catalog, normalization, separatorGroups, output, depth + 1);
            SplitAtomicAware(trimmed[(index + 1)..], catalog, normalization, separatorGroups, output, depth + 1);
            return;
        }

        var wordParts = Regex.Split(
            trimmed,
            @"\s+\band\b\s+",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (wordParts.Length > 1)
        {
            foreach (var part in wordParts)
            {
                SplitAtomicAware(part, catalog, normalization, separatorGroups, output, depth + 1);
            }
            return;
        }

        output.Add(trimmed);
    }

    private static int FindSplitIndex(
        string value,
        char[] separators,
        PersonalGenreCatalog catalog,
        GenreNormalizationSnapshot? normalization)
    {
        var first = -1;
        for (var index = 0; index < value.Length; index++)
        {
            if (Array.IndexOf(separators, value[index]) < 0)
            {
                continue;
            }
            if (first < 0)
            {
                first = index;
            }

            var left = value[..index].Trim();
            if (left.Length > 0 && GenreTermRecognizer.IsWholeValueRecognized(left, catalog, normalization))
            {
                return index;
            }
        }
        return first;
    }
}
