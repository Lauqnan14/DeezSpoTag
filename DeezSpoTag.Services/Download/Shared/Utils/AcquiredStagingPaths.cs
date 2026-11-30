namespace DeezSpoTag.Services.Download.Shared.Utils;

/// <summary>
/// The shared ".engine-acquired" staging-name convention: a partial download is written to a
/// sibling name, then promoted to the final path only once the acquisition is complete.
/// </summary>
public static class AcquiredStagingPaths
{
    public static string Build(string canonicalPath, string marker)
    {
        var extension = Path.GetExtension(canonicalPath);
        return Path.Join(
            Path.GetDirectoryName(canonicalPath) ?? string.Empty,
            Path.GetFileNameWithoutExtension(canonicalPath) + marker + extension);
    }

    public static bool IsStaging(string path, string marker)
        => Path.GetFileNameWithoutExtension(path).EndsWith(marker, StringComparison.Ordinal);

    public static string ResolveCanonical(string stagingPath, string marker)
    {
        var extension = Path.GetExtension(stagingPath);
        var stem = Path.GetFileNameWithoutExtension(stagingPath);
        return Path.Join(
            Path.GetDirectoryName(stagingPath) ?? string.Empty,
            stem[..^marker.Length] + extension);
    }
}
