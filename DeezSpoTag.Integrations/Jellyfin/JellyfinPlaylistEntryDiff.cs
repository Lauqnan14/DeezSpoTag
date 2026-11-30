namespace DeezSpoTag.Integrations.Jellyfin;

/// <summary>
/// The shared Jellyfin entry diff: which catalog ids are already held and which physical entries
/// must be retired. An entry without its own id can never be removed safely, so it is skipped.
/// </summary>
public static class JellyfinPlaylistEntryDiff
{
    public static (HashSet<string> Retained, List<string> StaleEntryIds) Split(
        IEnumerable<string> orderedItemIds,
        IEnumerable<JellyfinPlaylistEntry> entries)
    {
        var expected = orderedItemIds
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var retained = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var staleEntryIds = new List<string>();
        foreach (var entry in entries)
        {
            if (string.IsNullOrWhiteSpace(entry.PlaylistEntryId))
            {
                continue;
            }
            if (!expected.Contains(entry.ItemId) || !retained.Add(entry.ItemId))
            {
                staleEntryIds.Add(entry.PlaylistEntryId);
            }
        }
        return (retained, staleEntryIds);
    }
}
