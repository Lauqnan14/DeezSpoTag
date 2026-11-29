namespace DeezSpoTag.Core.Utils;

/// <summary>
/// Physical tag names that carry the Genre or Style musical dimensions.
/// </summary>
/// <remarks>
/// Downloads, QuickTag and AutoTag each support several containers. Keeping the
/// recognition here prevents a raw STYLE or SUBGENRE field from bypassing the
/// same spelling preferences that apply to the dedicated Genre field.
/// </remarks>
public static class GenreTagFieldNames
{
    public static readonly IReadOnlyList<string> StyleNames =
    [
        "STYLE", "SUBGENRE", "SUB-GENRE", "SUB_GENRE", "SUBSTYLE"
    ];

    public static bool IsGenre(string? rawName)
    {
        var normalized = rawName?.Trim() ?? string.Empty;
        return normalized.Equals("TCON", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("GENRE", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("©gen", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("----:com.apple.iTunes:GENRE", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("iTunes:GENRE", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("com.apple.iTunes:GENRE", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsStyle(string? rawName)
    {
        var normalized = rawName?.Trim() ?? string.Empty;
        return StyleNames.Any(name => name.Equals(normalized, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsGenreOrStyle(string? rawName) => IsGenre(rawName) || IsStyle(rawName);
}
