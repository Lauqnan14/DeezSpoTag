namespace DeezSpoTag.Services.Genre;

using System.Text.RegularExpressions;

/// <summary>
/// Turns the research wording of a term's Associations notes into clean,
/// structured values.
///
/// The research workbooks wrote whole sentences into these fields, including
/// citations and several labels in one string. Style Construction needs one
/// label name and one era label with year ranges, so the wording is cleaned on
/// every read. This also cleans older saved edits and configuration imports,
/// which still carry the prose form.
/// </summary>
public static class GenreAssociationCleaner
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(100);

    private static readonly Regex Brackets = new(@"\([^()]*\)|\[[^\[\]]*\]",
        RegexOptions.CultureInvariant, Timeout);

    private static readonly Regex LicensePhrase = new(
        @"\b(?:(?:under|with)\s+exclusive\s+licen[cs]e(?:\s+to)?|in\s+association\s+with|exclusive\s+licen[cs]e\s+to)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout);

    private static readonly Regex ProsePrefix = new(
        @"^(?:later|earlier|other|also|subsequent|from|via|including|reissues?|compilation path|parallel catalogues?)\b[\s:]*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout);

    private static readonly Regex LabelSeparator = new(@"[;/]|\.\s+(?=[A-Z])",
        RegexOptions.CultureInvariant, Timeout);

    private static readonly Regex Whitespace = new(@"[\s\r\n]+",
        RegexOptions.CultureInvariant, Timeout);

    public static IReadOnlyList<string> CleanLabels(string? prose)
    {
        if (string.IsNullOrWhiteSpace(prose))
        {
            return [];
        }

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        // A licensing credit names two parties: the rights holder before the
        // phrase and the licensee after it. Both are useful, the phrase is not.
        var license = LicensePhrase.Match(prose);
        var segments = license.Success
            ? new[] { prose[..license.Index], prose[(license.Index + license.Length)..] }
            : new[] { prose };
        foreach (var segment in segments)
        {
            foreach (var part in LabelSeparator.Split(RemoveBrackets(segment)))
            {
                var name = CleanName(part);
                var key = new string(name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
                if (key.Length > 0 && seen.Add(key))
                {
                    result.Add(name);
                }
            }
        }

        return result;
    }

    /// <summary>Cleans a shipped or legacy era. Ranges stay with their term.</summary>
    public static string CleanEraLabel(string? prose)
    {
        if (string.IsNullOrWhiteSpace(prose))
        {
            return string.Empty;
        }

        var first = Regex.Split(RemoveBrackets(prose), ";|/", RegexOptions.CultureInvariant, Timeout)
            .FirstOrDefault(part => !string.IsNullOrWhiteSpace(part));
        return CleanName(first ?? string.Empty);
    }

    /// <summary>
    /// One numeric span per era. The shipped catalog now stores exactly one
    /// range per term, so the label is derived from that range, never from the
    /// research wording.
    /// </summary>
    public static string CanonicalEraLabel(ResearchEra? era)
        => era is null ? string.Empty : FormatEra(era.Ranges);

    public static string FormatEra(IReadOnlyList<ResearchEraRange> ranges)
    {
        if (ranges.Count == 0)
        {
            return string.Empty;
        }

        var range = ranges[0];
        var start = EraToken(range.Start);
        var end = range.End is null ? "present" : EraToken(range.End.Value);
        return start == end ? start : start + "–" + end;
    }

    private static string EraToken(int year)
        => year < 0
            ? FormattableString.Invariant($"{-year} BCE")
            : year.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string CleanName(string value)
    {
        var text = LicensePhrase.Split(value, 2)[0];
        text = RemoveBrackets(text);
        text = ProsePrefix.Replace(text.Trim(), string.Empty);
        var colon = text.LastIndexOf(':');
        if (colon >= 0)
        {
            text = text[(colon + 1)..];
        }

        return Whitespace.Replace(text, " ").Trim(' ', '\t', '\r', '\n', ';', ',', '-', '.', '/', ':');
    }

    private static string RemoveBrackets(string value)
    {
        var text = value;
        string previous;
        do
        {
            previous = text;
            text = Brackets.Replace(text, " ");
        }
        while (!string.Equals(previous, text, StringComparison.Ordinal) && text.Length < 20_000);
        return text;
    }
}
