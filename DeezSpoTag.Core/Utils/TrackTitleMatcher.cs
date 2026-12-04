using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace DeezSpoTag.Core.Utils;

public static class TrackTitleMatcher
{
    private const string JacksonFiveName = "jackson 5";
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    private static readonly string[] RemovableVersionMarkers =
    {
        "remaster", "remastered", "radio edit", "single version", "album version",
        "original mix", "edit", "mono", "stereo", "clean", "explicit",
        "dolby atmos version", "atmos version", "bonus track"
    };

    private static readonly string[] ToxicVariantMarkers =
    {
        "cover", "karaoke", "parody", "tribute"
    };

    private static readonly string[] StrictVariantMarkers =
    {
        "instrumental", "live", "acoustic", "remix", "demo", "sped up", "slowed", "nightcore",
        "acapella", "a cappella", "made famous by", "made popular by", "as made famous by",
        // "remaster" alone also matches "remastered"/"remasters" via substring.
        "remaster"
    };

    public static bool HasVersionDrift(string? expected, string? actual)
    {
        if (string.IsNullOrWhiteSpace(expected) || string.IsNullOrWhiteSpace(actual))
        {
            return false;
        }

        var expectedSignature = BuildSignature(expected);
        var actualSignature = BuildSignature(actual);
        return HasIncompatibleVariants(expectedSignature, actualSignature);
    }

    public static bool TitlesMatch(string? expected, string? actual)
        => MatchTitles(expected, actual, allowContainment: true);

    private static readonly Regex FeaturedCreditClauseRegex = new(
        @"[\(\[]\s*(?:feat\.?|ft\.?|featuring|with)\s+([^)\]]+)[\)\]]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    public static bool RecordingTitlesMatch(string? expected, string? actual)
    {
        // Featured credits are metadata; an arbitrary shorter song title is not.
        // Spotify writes collaborator credits as "(with …)" as well as "(feat. …)".
        return !HasVersionDrift(expected, actual)
            && MatchTitles(StripFeaturedCredits(expected), StripFeaturedCredits(actual), allowContainment: false);
    }

    /// <summary>
    /// True when <paramref name="artist"/> is named in a parenthetical collaborator
    /// credit on <paramref name="title"/>, such as "(feat. …)" or "(with …)".
    /// </summary>
    public static bool ArtistIsNamedInRecordingCredit(string? artist, string? title)
    {
        if (string.IsNullOrWhiteSpace(artist) || string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        return FeaturedCreditClauseRegex.Matches(title)
            .Any(match => ArtistsMatch(artist, match.Groups[1].Value));
    }

    private static string StripFeaturedCredits(string? title)
    {
        var value = FeaturedCreditClauseRegex.Replace(title ?? string.Empty, string.Empty);
        return Regex.Replace(value, @"\s+(?:feat\.?|ft\.?|featuring)\s+[^([\]]*$", string.Empty,
            RegexOptions.IgnoreCase, RegexTimeout);
    }

    private static bool MatchTitles(string? expected, string? actual, bool allowContainment)
    {
        if (HasVersionDrift(expected, actual))
        {
            return false;
        }

        var expectedSignature = BuildSignature(expected);
        var actualSignature = BuildSignature(actual);

        if (string.IsNullOrWhiteSpace(expectedSignature.BaseTitle) || string.IsNullOrWhiteSpace(actualSignature.BaseTitle))
        {
            return false;
        }

        return expectedSignature.BaseTitle == actualSignature.BaseTitle
            || (!string.IsNullOrWhiteSpace(expectedSignature.CompactTitle)
                && expectedSignature.CompactTitle == actualSignature.CompactTitle)
            || (allowContainment && HasSafeContainmentMatch(expectedSignature.BaseTitle, actualSignature.BaseTitle));
    }

    /// <summary>
    /// True when the incoming title is the same work with the same variant intent as
    /// the source title but different variant wording (e.g. "Song (Live)" vs
    /// "Song (Live at Wembley)", "Song (Remastered)" vs "Song (2011 Remaster)").
    /// In that case the match is valid but the provider must not overwrite the
    /// source's own title wording — only the tags the source is missing.
    /// </summary>
    public static bool ShouldPreserveSourceTitleWording(string? sourceTitle, string? incomingTitle)
    {
        if (TrackIdentityTrust.IsWeakMetadataValue(sourceTitle)
            || TrackIdentityTrust.IsWeakMetadataValue(incomingTitle))
        {
            return false;
        }

        var source = BuildSignature(sourceTitle);
        var incoming = BuildSignature(incomingTitle);
        if (source.BaseTitle.Length == 0 || incoming.BaseTitle.Length == 0)
        {
            return false;
        }

        if (HasIncompatibleVariants(source, incoming))
        {
            return false;
        }

        // Same work = identical core title once every variant section (parenthesized
        // segments and variant-marked dash tails) is removed from both sides. The
        // signature base alone is not enough because non-edition variant sections
        // ("(Live)") stay in the base text.
        var sourceCore = BuildCoreTitleWithoutVariantSections(sourceTitle);
        var incomingCore = BuildCoreTitleWithoutVariantSections(incomingTitle);
        if (sourceCore.Length == 0
            || !string.Equals(sourceCore, incomingCore, StringComparison.Ordinal))
        {
            return false;
        }

        var sourceRaw = NormalizeText(sourceTitle);
        var incomingRaw = NormalizeText(incomingTitle);
        return !string.Equals(sourceRaw, incomingRaw, StringComparison.Ordinal);
    }

    /// <summary>
    /// Core work title after featured credits, edition markers and variant sections are
    /// removed. Used only by recording-identity comparisons, never by generic title matching.
    /// </summary>
    public static string CoreWorkTitle(string? title)
    {
        var value = StripFeaturedCredits(title);
        // A dash tail naming a mix ("Song - Club Mix") is the same core work as
        // the parenthesized form ("Song (Club Mix)"); it is not a different song.
        var dash = value.LastIndexOf(" - ", StringComparison.Ordinal);
        if (dash >= 0 && value[(dash + 3)..].Contains("mix", StringComparison.OrdinalIgnoreCase))
        {
            value = value[..dash];
        }
        return BuildCoreTitleWithoutVariantSections(value);
    }

    private static string BuildCoreTitleWithoutVariantSections(string? title)
    {
        var normalized = NormalizeText(title);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return string.Empty;
        }

        var core = Regex.Replace(
            normalized,
            @"\([^)]*\)|\[[^\]]*\]|\{[^}]*\}",
            " ",
            RegexOptions.None,
            RegexTimeout);

        // A trailing "- …" tail counts as a variant section only when it carries a
        // variant marker ("song - live at wembley"); plain subtitles ("song - part 2")
        // stay part of the core title.
        var dashIndex = core.LastIndexOf(" - ", StringComparison.Ordinal);
        if (dashIndex >= 0)
        {
            var tail = core[(dashIndex + 3)..];
            if (ContainsAnyVariantMarker(tail))
            {
                core = core[..dashIndex];
            }
        }

        core = Regex.Replace(core, @"[^\p{L}\p{Nd}]+", " ", RegexOptions.None, RegexTimeout);
        return Regex.Replace(core, @"\s+", " ", RegexOptions.None, RegexTimeout).Trim();
    }

    private static bool ContainsAnyVariantMarker(string value)
    {
        var normalized = NormalizeText(value);
        return StrictVariantMarkers.Any(marker => normalized.Contains(marker, StringComparison.Ordinal))
            || ToxicVariantMarkers.Any(marker => normalized.Contains(marker, StringComparison.Ordinal));
    }

    /// <summary>
    /// True when a candidate title is the same work as the source title.
    /// Punctuation, edition markers, and featured-artist containment are allowed.
    /// Near-miss alternative titles from the same artist (Close vs Closer) are not.
    /// Weak or empty source titles are treated as compatible so they can be filled in.
    /// </summary>
    public static bool HasCompatibleTitleIdentity(string? sourceTitle, string? candidateTitle)
    {
        if (TrackIdentityTrust.IsWeakMetadataValue(sourceTitle))
        {
            return true;
        }

        return TitlesMatch(sourceTitle, candidateTitle);
    }

    public static bool ArtistsMatch(string? expected, string? actual)
    {
        var expectedArtists = ExpandComparableArtists(expected);
        var actualArtists = ExpandComparableArtists(actual);
        if (expectedArtists.Count == 0 || actualArtists.Count == 0)
        {
            return false;
        }

        return expectedArtists.Any(exp => actualArtists.Any(act =>
            exp == act
            || (exp != JacksonFiveName && act != JacksonFiveName
                && (exp.Contains(act, StringComparison.Ordinal)
                    || act.Contains(exp, StringComparison.Ordinal)))));
    }

    public static bool StrictArtistsMatch(string? expected, string? actual)
    {
        var expectedArtists = ExpandComparableArtists(expected);
        var actualArtists = ExpandComparableArtists(actual);
        if (expectedArtists.Count == 0 || actualArtists.Count == 0)
        {
            return false;
        }

        return expectedArtists.Any(expectedArtist => actualArtists.Contains(expectedArtist, StringComparer.Ordinal));
    }

    public static string NormalizeText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var normalized = value.Trim().ToLowerInvariant();
        normalized = Regex.Replace(normalized, @"\s+", " ", RegexOptions.None, RegexTimeout);
        // "Rmx" is the standard release-title abbreviation of "Remix". Without expanding it,
        // a request for the abbreviated remix looks like the ORIGINAL recording, so every
        // catalogue's explicit "(Remix)" candidate is wrongly rejected as a different version,
        // and the strict equality check fails on "rmx" != "remix".
        normalized = Regex.Replace(normalized, @"\brmx\b", "remix", RegexOptions.None, RegexTimeout);
        return normalized;
    }

    public static string RemoveAtmosVersionMarker(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        return Regex.Replace(
            value.Trim(),
            @"\s*[\(\[]\s*(?:dolby\s+)?atmos(?:\s+version)?\s*[\)\]]\s*$",
            string.Empty,
            RegexOptions.IgnoreCase,
            RegexTimeout).Trim();
    }

    private static TrackTitleSignature BuildSignature(string? value)
    {
        var normalized = NormalizeText(value);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return TrackTitleSignature.Empty;
        }

        var toxicVariants = ExtractVariants(normalized, ToxicVariantMarkers);
        var strictVariants = ExtractVariants(normalized, StrictVariantMarkers);
        var cleaned = RemoveTrailingVersionSection(normalized, '(', ')');
        cleaned = RemoveTrailingVersionSection(cleaned, '[', ']');
        cleaned = Regex.Replace(
            cleaned,
            @"\s+-\s+(remaster(?:ed)?|radio edit|single version|album version|original mix|edit|mono|stereo|clean|explicit)$",
            string.Empty,
            RegexOptions.IgnoreCase,
            RegexTimeout);
        cleaned = Regex.Replace(cleaned, @"[^\p{L}\p{Nd}]+", " ", RegexOptions.None, RegexTimeout);
        cleaned = Regex.Replace(cleaned, @"\s+", " ", RegexOptions.None, RegexTimeout).Trim();
        var compact = Regex.Replace(cleaned, @"\s+", string.Empty, RegexOptions.None, RegexTimeout);

        return new TrackTitleSignature(cleaned, compact, toxicVariants, strictVariants);
    }

    private static HashSet<string> ExpandComparableArtists(string? artists)
    {
        return ArtistNameNormalizer
            .ExpandArtistNames(new[] { NormalizeText(artists) })
            .Select(NormalizeComparableIdentity)
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .ToHashSet(StringComparer.Ordinal);
    }

    private static string NormalizeComparableIdentity(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var decomposed = value.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (var character in decomposed)
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(character);
            if (category == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            builder.Append(char.IsLetterOrDigit(character) ? character : ' ');
        }

        var identity = Regex.Replace(
            builder.ToString().Normalize(NormalizationForm.FormC),
            @"\s+",
            " ",
            RegexOptions.None,
            RegexTimeout).Trim();

        return identity is "the jackson five" or "jackson five" or "the jackson 5" or JacksonFiveName
            ? JacksonFiveName
            : identity;
    }

    private static bool HasIncompatibleVariants(TrackTitleSignature expected, TrackTitleSignature actual)
    {
        if (actual.ToxicVariants.Count > 0 && expected.ToxicVariants.Count == 0)
        {
            return true;
        }

        if (expected.ToxicVariants.Count != actual.ToxicVariants.Count
            || !expected.ToxicVariants.SetEquals(actual.ToxicVariants))
        {
            return true;
        }

        return expected.StrictVariants.Count != actual.StrictVariants.Count
            || !expected.StrictVariants.SetEquals(actual.StrictVariants);
    }

    private static HashSet<string> ExtractVariants(string title, IEnumerable<string> markers)
    {
        return markers
            .Where(marker => title.Contains(marker, StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);
    }

    private static bool HasSafeContainmentMatch(string expectedTitle, string actualTitle)
    {
        var shorter = expectedTitle.Length <= actualTitle.Length ? expectedTitle : actualTitle;
        var longer = expectedTitle.Length > actualTitle.Length ? expectedTitle : actualTitle;
        if (shorter.Length < 4)
        {
            return false;
        }

        // Require the shorter title as a whole-word phrase so "close" does not match "closer".
        var pattern = $@"\b{Regex.Escape(shorter)}\b";
        return Regex.IsMatch(longer, pattern, RegexOptions.None, RegexTimeout);
    }

    private static string RemoveTrailingVersionSection(string value, char startChar, char endChar)
    {
        var cleaned = value;
        while (true)
        {
            var startIndex = cleaned.LastIndexOf(startChar);
            var endIndex = cleaned.LastIndexOf(endChar);
            if (startIndex < 0 || endIndex <= startIndex)
            {
                return cleaned.Trim();
            }

            var content = cleaned[(startIndex + 1)..endIndex].ToLowerInvariant();
            if (!RemovableVersionMarkers.Any(marker => content.Contains(marker, StringComparison.Ordinal)))
            {
                return cleaned.Trim();
            }

            cleaned = (cleaned[..startIndex] + cleaned[(endIndex + 1)..]).Trim();
        }
    }

    private sealed record TrackTitleSignature(
        string BaseTitle,
        string CompactTitle,
        HashSet<string> ToxicVariants,
        HashSet<string> StrictVariants)
    {
        public static TrackTitleSignature Empty { get; } = new(
            string.Empty,
            string.Empty,
            new HashSet<string>(StringComparer.Ordinal),
            new HashSet<string>(StringComparer.Ordinal));
    }
}
