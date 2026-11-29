namespace DeezSpoTag.Services.Genre;

using DeezSpoTag.Core.Utils;

/// <summary>
/// Applies the user's saved spelling conventions. The rewrite itself lives in
/// Core so downloads, QuickTag and the AutoTag provider stage can use the exact
/// same implementation as the terminal writer.
/// </summary>
public static class GenreSpellingConventions
{
    public static string Apply(string value, IReadOnlyList<PersonalGenreSpellingConvention>? conventions)
        => DeezSpoTag.Core.Utils.GenreSpellingConventions.Apply(
            value,
            conventions?.Select(item =>
                new GenreSpellingConventionOption(item.Key, item.Spelling)).ToArray());
}
