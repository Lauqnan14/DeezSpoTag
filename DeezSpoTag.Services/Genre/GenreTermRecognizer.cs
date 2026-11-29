namespace DeezSpoTag.Services.Genre;

using DeezSpoTag.Core.Utils;

/// <summary>
/// Decides whether a complete metadata value is already one known term.
///
/// The reader and Genre Normalization both ask this before they split on a
/// separator. Recognition order is the saved normalization alias, then the
/// researched exclusion and ambiguity lists, then the taxonomy (canonical names,
/// researched aliases and custom terms). A value that matches any of those is
/// one term.
/// </summary>
public static class GenreTermRecognizer
{
    public static bool IsWholeValueRecognized(
        string? value,
        PersonalGenreCatalog? catalog = null,
        GenreNormalizationSnapshot? normalization = null)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        catalog ??= PersonalGenreCatalog.Default;
        if (!GenreTagAliasNormalizer.CanUseWholeAlias(value, normalization?.AliasMap)) return false;
        var key = GenreTagAliasNormalizer.ToLookupKey(value);
        if (key.Length == 0)
        {
            return false;
        }

        if (normalization?.AliasMap.ContainsKey(key) == true || normalization?.AtomicKeys.Contains(key) == true)
        {
            return true;
        }

        if (catalog.IsResearchedExclusion(value) || catalog.IsResearchedAmbiguity(value))
        {
            return true;
        }

        // A value such as "Soul and Funk" is a composite of known terms, not
        // one whole value. Keep "R&B" and "Rhythm and Blues" atomic: their
        // parts are not independently known terms.
        var lookupStatus = catalog.LookupLabel(value).Status;
        if (lookupStatus == PersonalGenreCatalog.LabelLookupStatus.None
            && GenreTagAliasNormalizer.ContainsCompositeSeparator(value)
            && normalization?.AliasMap.ContainsKey(key) != true)
        {
            var parts = System.Text.RegularExpressions.Regex.Split(
                    value, @"\s+\band\b\s+|[/\&]", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                .Select(part => part.Trim())
                .Where(part => part.Length > 0)
                .ToArray();
            if (parts.Length >= 2 && parts.All(part => catalog.TryMatch(part, out _)))
            {
                return false;
            }
        }

        return lookupStatus != PersonalGenreCatalog.LabelLookupStatus.None;
    }

    /// <summary>
    /// Whether an alias-map entry reflects a user's explicit spelling rather
    /// than the shipped catalogue name that is map-backed for every known term.
    /// Shipped names still follow the Capitalize genres preference; only an
    /// explicit Original name or custom term is written verbatim.
    /// </summary>
    public static bool IsUserPreferredSpelling(
        string value, IReadOnlyDictionary<string, string> aliasMap)
    {
        var key = GenreTagAliasNormalizer.ToLookupKey(value);
        if (key.Length == 0 || !aliasMap.TryGetValue(key, out var written)
            || string.IsNullOrWhiteSpace(written))
        {
            return false;
        }

        if (!PersonalGenreCatalog.Default.TryMatch(value, out var shipped))
        {
            return true;
        }

        return !string.Equals(written.Trim(), shipped.Name, StringComparison.Ordinal);
    }
}
