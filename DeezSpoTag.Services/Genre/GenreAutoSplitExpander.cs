namespace DeezSpoTag.Services.Genre;

/// <summary>
/// The outcome of expanding one snapshot's observations by Auto-Split:
/// the expanded snapshot plus the blocked pieces that were dropped, with
/// reasons, so they appear in the decision trail as deliberate removals.
/// </summary>
public sealed record GenreAutoSplitExpansion(
    GenreSemanticSnapshot Snapshot,
    IReadOnlyList<RemovedGenreTagValue> Removed);

/// <summary>
/// The runtime Auto-Split stage. It runs inside Genre Intelligence after
/// ordinary tagging and before Genre Normalization/classification: each
/// Genre/Style value is cut on its configured separators and every piece is
/// judged whole against the taxonomy and the expanded blocklist. Known pieces
/// continue as separate observations for classification, blocked pieces are
/// dropped with a recorded reason, and unknown pieces pass through exactly
/// as found for the preserve step. Values already recognised whole (saved
/// split rules, keep-combined preferences, atomic names) are never touched,
/// so existing user preferences always win.
/// </summary>
public static class GenreAutoSplitExpander
{
    public static GenreAutoSplitExpansion Expand(
        GenreSemanticSnapshot snapshot,
        PersonalGenreCatalog catalog,
        GenreNormalizationSnapshot normalization,
        IReadOnlyList<char> separators)
    {
        var expanded = new List<GenreTagObservation>();
        var removed = new List<RemovedGenreTagValue>();
        foreach (var observation in snapshot.Observations)
        {
            if (observation.InputField is not (PersonalGenreTaxonKind.Genre
                    or PersonalGenreTaxonKind.Style
                    or PersonalGenreTaxonKind.Substyle))
            {
                expanded.Add(observation);
                continue;
            }

            var raw = (observation.OriginalValue ?? observation.RawValue ?? string.Empty).Trim();
            if (raw.Length == 0
                || !GenreCompositeDetector.TryAutoSplitKnownTags(
                    raw, catalog, normalization, separators, out var pieces))
            {
                expanded.Add(observation);
                continue;
            }

            var source = observation.OriginalValue ?? raw;
            foreach (var piece in pieces)
            {
                if (piece.Blocked)
                {
                    removed.Add(new RemovedGenreTagValue(
                        piece.Raw,
                        observation.InputField,
                        $"'{piece.Raw}' is blocked by the saved Genre Normalization block list.",
                        observation.Origin));
                    continue;
                }

                expanded.Add(new GenreTagObservation(
                    piece.Raw,
                    observation.InputField,
                    Order: 0,
                    observation.Origin)
                {
                    OriginalValue = source,
                    KeepCombined = observation.KeepCombined,
                    PhysicalTag = observation.PhysicalTag
                });
            }
        }

        return new GenreAutoSplitExpansion(
            new GenreSemanticSnapshot(expanded, snapshot.ReadAtUtc), removed);
    }
}
