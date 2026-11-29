namespace DeezSpoTag.Core.Utils;

using System.Text.RegularExpressions;

/// <summary>
/// One shared word and the spelling the user wants written wherever that word
/// appears. Keys are lookup keys such as hiphop; spelling is written verbatim.
/// </summary>
public sealed record GenreSpellingConventionOption(string Key, string Spelling);

/// <summary>
/// Rewrites one shared word inside a value without merging the terms that carry
/// it. Lives in Core so every tag-writing path can apply the same preference,
/// including the download tagger and QuickTag, not just the AutoTag terminal stage.
/// </summary>
public static class GenreSpellingConventions
{
    public static string Apply(string value, IReadOnlyList<GenreSpellingConventionOption>? conventions)
    {
        if (string.IsNullOrWhiteSpace(value) || conventions is null || conventions.Count == 0)
        {
            return value;
        }

        var output = value;
        foreach (var convention in conventions)
        {
            var key = new string((convention.Key ?? string.Empty)
                .Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
            var spelling = convention.Spelling?.Trim() ?? string.Empty;
            if (key.Length == 0 || spelling.Length == 0)
            {
                continue;
            }

            var pattern = string.Join(@"[\s\-]*", key.Select(character => Regex.Escape(character.ToString())));
            output = Regex.Replace(
                output,
                $@"(?<![0-9A-Za-z]){pattern}(?![0-9A-Za-z])",
                spelling,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                TimeSpan.FromMilliseconds(250));
        }

        return output;
    }
}
