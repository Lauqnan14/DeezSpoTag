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

        var groups = BuildReviewSeparatorGroups(separators);
        if (groups.Count == 0)
        {
            return false;
        }

        var pieces = new List<string>();
        SplitAtomicAware(raw, catalog, normalization, groups, pieces, depth: 0);
        if (pieces.Count < 2)
        {
            return false;
        }

        var result = new List<PersonalGenreReviewComponent>(pieces.Count);
        foreach (var piece in pieces)
        {
            var (taxon, matchedBy) = MatchComponent(piece, catalog, normalization);
            result.Add(taxon is null
                ? new PersonalGenreReviewComponent(piece, null, null, null, null, false)
                : new PersonalGenreReviewComponent(
                    piece,
                    taxon.Id,
                    taxon.Name,
                    taxon.Kind.ToString(),
                    matchedBy,
                    GenreTagAliasNormalizer.ContainsCompositeSeparator(piece)));
        }

        if (!result.Any(component => component.Resolved))
        {
            return false;
        }

        components = result;
        return true;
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
        int depth)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0)
        {
            return;
        }
        if (depth > 8 || GenreTermRecognizer.IsWholeValueRecognized(trimmed, catalog, normalization))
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
