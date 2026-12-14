using System.Text.RegularExpressions;
using System.Collections.ObjectModel;
using DeezSpoTag.Core.Models.Settings;

namespace DeezSpoTag.Core.Utils;

public static class GenreTagAliasNormalizer
{
    private static readonly char[] CompositeGenreSeparators = ['/', '\\', ',', ';', '&'];
    public static readonly string[] DefaultBlockedGenres = ["other", "others", "World", "Worldwide", "international"];
    private static readonly IReadOnlyDictionary<string, string> EmptyMap =
        new Dictionary<string, string>(StringComparer.Ordinal);

    private sealed class CompositeAliasLookup(
        IDictionary<string, string> aliases,
        IReadOnlyDictionary<string, IReadOnlyList<string>> approvedSplits,
        IReadOnlySet<string> keepCombined,
        IReadOnlySet<string>? listSensitiveKeys)
        : ReadOnlyDictionary<string, string>(aliases)
    {
        public IReadOnlyDictionary<string, IReadOnlyList<string>> ApprovedSplits { get; } = approvedSplits;
        public IReadOnlySet<string> KeepCombined { get; } = keepCombined;
        public IReadOnlySet<string>? ListSensitiveKeys { get; } = listSensitiveKeys;
    }

    /// <summary>
    /// Compiles explicit composite preferences alongside the spelling lookup that
    /// existing writers already carry. They are not spelling aliases: an approved
    /// split is multi-valued even when automatic splitting is off.
    /// </summary>
    public static IReadOnlyDictionary<string, string> WithCompositePreferences(
        IDictionary<string, string> aliases,
        IReadOnlyDictionary<string, IReadOnlyList<string>> approvedSplits,
        IReadOnlySet<string> keepCombined,
        IReadOnlySet<string>? listSensitiveKeys = null)
        => new CompositeAliasLookup(aliases, approvedSplits, keepCombined, listSensitiveKeys);

    // Slash spellings can be equivalent labels without making a comma/semicolon
    // list of separate tags that same label. Explicit composite decisions still win.
    public static bool CanUseWholeAlias(string value, IReadOnlyDictionary<string, string>? aliasMap)
        => value.IndexOfAny([',', ';']) < 0
            || aliasMap is not CompositeAliasLookup lookup
            || lookup.ListSensitiveKeys?.Contains(ToLookupKey(value)) != true
            || HasCompositePreference(value, aliasMap);

    public static bool IsKeptCombined(string value, IReadOnlyDictionary<string, string>? aliasMap)
        => aliasMap is CompositeAliasLookup lookup && lookup.KeepCombined.Contains(ToLookupKey(value));

    public static bool HasCompositePreference(string value, IReadOnlyDictionary<string, string>? aliasMap)
    {
        var key = ToLookupKey(value);
        return aliasMap is CompositeAliasLookup lookup
            && (lookup.KeepCombined.Contains(key) || lookup.ApprovedSplits.ContainsKey(key));
    }

    public static IReadOnlyDictionary<string, string> WithAliasesFrom(
        IReadOnlyDictionary<string, string> prepared,
        IDictionary<string, string> aliases)
        => prepared is CompositeAliasLookup lookup
            ? WithCompositePreferences(aliases, lookup.ApprovedSplits, lookup.KeepCombined, lookup.ListSensitiveKeys)
            : new ReadOnlyDictionary<string, string>(aliases);

    public static IReadOnlyDictionary<string, string> BuildAliasMap(IEnumerable<GenreTagAliasRule>? rules)
    {
        if (rules == null)
        {
            return EmptyMap;
        }

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var rule in rules)
        {
            if (rule == null)
            {
                continue;
            }

            var canonical = rule.Canonical?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(canonical))
            {
                continue;
            }

            var key = ToLookupKey(rule.Alias);
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            map[key] = canonical;
        }

        return map.Count == 0
            ? EmptyMap
            : map;
    }

    public static List<GenreTagAliasRule> NormalizeRules(IEnumerable<GenreTagAliasRule>? rules)
    {
        var normalized = new List<GenreTagAliasRule>();
        if (rules == null)
        {
            return normalized;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in rules)
        {
            if (rule == null)
            {
                continue;
            }

            var alias = rule.Alias?.Trim() ?? string.Empty;
            var canonical = rule.Canonical?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(alias) || string.IsNullOrWhiteSpace(canonical))
            {
                continue;
            }

            var key = ToLookupKey(alias);
            if (string.IsNullOrWhiteSpace(key) || !seen.Add(key))
            {
                continue;
            }

            normalized.Add(new GenreTagAliasRule
            {
                Alias = alias,
                Canonical = canonical,
                Enabled = rule.Enabled
            });
        }

        return normalized;
    }

    public static List<string> NormalizeBlockedValues(IEnumerable<string>? values)
    {
        return DedupeValues(values ?? DefaultBlockedGenres);
    }



    public static string NormalizeValue(string value, IReadOnlyDictionary<string, string>? aliasMap)
    {
        var trimmed = value?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return string.Empty;
        }

        if (CanUseWholeAlias(trimmed, aliasMap) && TryNormalizeAliasMatch(trimmed, aliasMap, out var normalized))
        {
            return normalized;
        }

        return trimmed;
    }

    public static List<string> NormalizeAndExpandValues(
        IEnumerable<string>? values,
        IReadOnlyDictionary<string, string>? aliasMap,
        bool splitComposite,
        Func<string, bool>? isAtomic = null)
    {
        var output = new List<string>();
        if (values == null)
        {
            return output;
        }

        foreach (var rawValue in values)
        {
            if (string.IsNullOrWhiteSpace(rawValue))
            {
                continue;
            }

            output.AddRange(ExpandOne(rawValue.Trim(), aliasMap, splitComposite, isAtomic, blocked: null));
        }

        return output;
    }

    public static List<string> NormalizeExpandFilterAndDedupeValues(
        IEnumerable<string>? values,
        IReadOnlyDictionary<string, string>? aliasMap,
        bool splitComposite,
        IEnumerable<string>? blockedValues = null,
        Func<string, bool>? isAtomic = null,
        IReadOnlyList<GenreSpellingConventionOption>? spellingConventions = null)
    {
        var output = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (_, expanded) in NormalizeWithEvidence(values, aliasMap, splitComposite, blockedValues, isAtomic, spellingConventions))
        {
            foreach (var value in expanded)
            {
                if (seen.Add(ToLookupKey(value))) output.Add(value);
            }
        }
        return output;
    }

    /// <summary>Returns each original value and the exact surviving values it produced.</summary>
    public static IEnumerable<(string Original, IReadOnlyList<string> Values)> NormalizeWithEvidence(
        IEnumerable<string>? values,
        IReadOnlyDictionary<string, string>? aliasMap,
        bool splitComposite,
        IEnumerable<string>? blockedValues = null,
        Func<string, bool>? isAtomic = null,
        IReadOnlyList<GenreSpellingConventionOption>? spellingConventions = null)
    {
        var blocked = BuildLookupKeySet(blockedValues);
        foreach (var rawValue in values ?? [])
        {
            if (string.IsNullOrWhiteSpace(rawValue))
            {
                continue;
            }

            var original = rawValue.Trim();
            var output = new List<string>();
            foreach (var expanded in ExpandOne(original, aliasMap, splitComposite, isAtomic, blocked))
            {
                var outputValue = IsKeptCombined(expanded, aliasMap)
                    ? expanded.Trim()
                    : GenreSpellingConventions.Apply(expanded.Trim(), spellingConventions);
                var key = ToLookupKey(outputValue);
                if (key.Length == 0 || blocked.Contains(ToLookupKey(expanded)) || blocked.Contains(key))
                {
                    continue;
                }

                output.Add(outputValue);
            }
            yield return (original, output);
        }
    }

    /// <summary>
    /// Applies an alias and, when the value is not one recognized term, splits it.
    /// Tokens are separated before the alias runs. A blocked source key therefore
    /// cannot be renamed into a different term, and a recognized term that contains
    /// a slash or a comma is never torn apart.
    /// </summary>
    private static List<string> ExpandOne(
        string trimmed,
        IReadOnlyDictionary<string, string>? aliasMap,
        bool splitComposite,
        Func<string, bool>? isAtomic,
        HashSet<string>? blocked,
        HashSet<string>? expanding = null,
        bool honorWholeAlias = true)
    {
        expanding ??= new HashSet<string>(StringComparer.Ordinal);
        var wholeKey = ToLookupKey(trimmed);
        if (blocked?.Contains(wholeKey) == true)
        {
            return [];
        }
        if (aliasMap is CompositeAliasLookup lookup)
        {
            if (lookup.KeepCombined.Contains(wholeKey))
            {
                return [trimmed];
            }
            if (lookup.ApprovedSplits.TryGetValue(wholeKey, out var parts))
            {
                // The approved parts are the requested output, not another round
                // of inferred splitting or cross-identity aliasing.
                return parts.Where(part => !string.IsNullOrWhiteSpace(part)
                        && blocked?.Contains(ToLookupKey(part)) != true)
                    .Select(part => part.Trim()).ToList();
            }
        }
        var tokens = RawTokens(trimmed, aliasMap, splitComposite, isAtomic, honorWholeAlias);
        var output = new List<string>();
        foreach (var token in tokens)
        {
            var sourceKey = ToLookupKey(token);
            if (sourceKey.Length == 0 || blocked?.Contains(sourceKey) == true)
            {
                continue;
            }

            if (sourceKey != wholeKey && aliasMap is CompositeAliasLookup tokenLookup
                && (tokenLookup.ApprovedSplits.ContainsKey(sourceKey) || tokenLookup.KeepCombined.Contains(sourceKey)))
            {
                output.AddRange(ExpandOne(token, aliasMap, splitComposite, isAtomic, blocked, expanding));
                continue;
            }

            // A token already being expanded must not follow its alias again.
            // Rap → "Rap, HipHop" would otherwise split back into Rap and recurse.
            if (!expanding.Add(sourceKey))
            {
                output.Add(token);
                continue;
            }

            try
            {
                var aliased = NormalizeValue(token, aliasMap);
                if (string.IsNullOrWhiteSpace(aliased))
                {
                    continue;
                }

                if (splitComposite
                    && !string.Equals(aliased, token, StringComparison.Ordinal)
                    && isAtomic?.Invoke(aliased) != true
                    && ContainsCompositeSeparator(aliased))
                {
                    output.AddRange(ExpandOne(aliased, aliasMap, splitComposite, isAtomic, blocked, expanding, honorWholeAlias: false));
                    continue;
                }

                output.Add(aliased);
            }
            finally
            {
                expanding.Remove(sourceKey);
            }
        }

        return output;
    }

    private static List<string> RawTokens(
        string trimmed,
        IReadOnlyDictionary<string, string>? aliasMap,
        bool splitComposite,
        Func<string, bool>? isAtomic,
        bool honorWholeAlias)
    {
        // A saved alias for the complete value wins before any separator split.
        // An alias target is expanded with this switch off, so "Rap, HipHop"
        // still splits even when its letters match the source alias key.
        var key = ToLookupKey(trimmed);
        // A saved alias for the whole value wins before any separator split.
        // The alias target is expanded with this switch off, so "Rap, HipHop"
        // still splits even when its letters match the source alias key.
        if (isAtomic?.Invoke(trimmed) == true
            || HasCompositePreference(trimmed, aliasMap)
            || (honorWholeAlias && key.Length > 0 && CanUseWholeAlias(trimmed, aliasMap) && aliasMap?.ContainsKey(key) == true))
        {
            return [trimmed];
        }

        // Even with composite splitting off, container list separators are
        // segmented (semicolon always; comma only when normalization is on,
        // per GenreValueTokenizer's Vorbis rules) so blocked pieces inside a
        // list are filtered instead of surviving inside a preserved value.
        return GenreValueTokenizer.Tokenize(trimmed, extension: null, normalizationEnabled: splitComposite,
            value => isAtomic?.Invoke(value) == true || HasCompositePreference(value, aliasMap));
    }

    public static bool ContainsCompositeSeparator(string value)
        => value.IndexOfAny(CompositeGenreSeparators) >= 0
            || Regex.IsMatch(value, @"\s+\band\b\s+",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));

    public static List<string> DedupeValues(
        IEnumerable<string>? values,
        IEnumerable<string>? blockedValues = null)
    {
        return NormalizeExpandFilterAndDedupeValues(
            values,
            aliasMap: null,
            splitComposite: false,
            blockedValues);
    }

    private static HashSet<string> BuildLookupKeySet(IEnumerable<string>? values)
    {
        var output = new HashSet<string>(StringComparer.Ordinal);
        if (values == null)
        {
            return output;
        }

        foreach (var key in values
            .Select(ToLookupKey)
            .Where(key => key.Length > 0))
        {
            output.Add(key);
        }

        return output;
    }

    private static bool TryNormalizeAliasMatch(
        string value,
        IReadOnlyDictionary<string, string>? aliasMap,
        out string normalized)
    {
        normalized = value;
        if (aliasMap == null || aliasMap.Count == 0)
        {
            return false;
        }

        var key = ToLookupKey(value);
        if (key.Length == 0
            || !aliasMap.TryGetValue(key, out var canonical)
            || string.IsNullOrWhiteSpace(canonical))
        {
            return false;
        }

        normalized = canonical.Trim();
        return true;
    }

    public static string ToLookupKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var normalized = value
            .Trim()
            .Where(static character => char.IsLetterOrDigit(character))
            .Select(static character => char.ToLowerInvariant(character))
            .ToArray();
        return new string(normalized);
    }
}
