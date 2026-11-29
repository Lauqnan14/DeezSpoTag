namespace DeezSpoTag.Services.Genre;

using System.Text.RegularExpressions;

/// <summary>One selectable value in a closed vocabulary picker.</summary>
public sealed record GenrePickerOption(
    string Value, string Label, string? Kind = null, IReadOnlyList<string>? LinkedValues = null);

/// <summary>The closed lists the vocabulary editor may choose from.</summary>
public sealed record GenrePickerOptions(
    IReadOnlyList<GenrePickerOption> Parents,
    IReadOnlyList<GenrePickerOption> Aliases,
    IReadOnlyList<GenrePickerOption> Statuses,
    IReadOnlyList<GenrePickerOption> Labels,
    IReadOnlyList<GenrePickerOption> Eras,
    IReadOnlyList<GenrePickerOption> Regions,
    IReadOnlyList<GenrePickerOption> Places,
    IReadOnlyList<GenrePickerOption> Countries);

/// <summary>
/// Builds the closed vocabularies the row editor selects from, and validates
/// that a saved edit only references values the app actually knows.
/// </summary>
/// <remarks>
/// Shipped catalogs stay read-only. User-created values are additive overrides
/// stored in <see cref="PersonalGenreControlledVocabulary"/>. Values already
/// present in saved edits are included so an older profile is not invalidated by
/// this change, and so a value can be removed from a row without being rejected
/// as unknown on the next save.
/// </remarks>
public static class PersonalGenreOptions
{
    public static IReadOnlyList<GenrePickerOption> Statuses { get; } =
    [
        new("Verified", "Verified"),
        new("Candidate", "Candidate"),
        new("Unverified", "Unverified"),
        new("", "Not recorded")
    ];

    public static GenrePickerOptions Build(
        PersonalGenreCatalog catalog,
        PersonalGenreControlledVocabulary? user,
        IReadOnlyList<PersonalGenreTermEdit>? existingEdits = null)
    {
        var edits = existingEdits ?? [];

        // Parents are references to real musical terms. The effective catalog's
        // parent graph already requires Genre or Style parents, so offer no others.
        var parents = catalog.Taxa
            .Where(taxon => taxon.Kind is PersonalGenreTaxonKind.Genre or PersonalGenreTaxonKind.Style)
            .Select(taxon => new GenrePickerOption(
                taxon.Id, taxon.Name, taxon.Kind.ToString().ToLowerInvariant()))
            .DistinctBy(option => option.Value, StringComparer.OrdinalIgnoreCase)
            .OrderBy(option => option.Label, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var aliasValues = catalog.Taxa
            .SelectMany(taxon => new[] { taxon.Name }.Concat(taxon.Aliases ?? []))
            .Concat(edits.SelectMany(edit => edit.Aliases ?? []));

        var research = ResearchedGenreCatalog.Current.Terms
            .Select(term => term.Research)
            .Where(record => record is not null)
            .Select(record => record!);

        var labels = research.SelectMany(record => record.Labels ?? [])
            .Concat(edits.SelectMany(edit => edit.Research?.Labels ?? []))
            .Concat(edits.SelectMany(edit => GenreAssociationCleaner.CleanLabels(edit.Research?.Label)))
            .Concat(user?.Labels?.Select(option => option.Name) ?? []);

        var eras = research
            .Select(record => GenreAssociationCleaner.CanonicalEraLabel(record.Era))
            .Concat(user?.Eras?.Select(option => option.Name) ?? []);

        var geo = GenreResearchGeoCatalog.Current;
        var regions = geo.Regions
            .Select(pair => new GenrePickerOption(pair.Key, pair.Value.Name, LinkedValues: pair.Value.Countries))
            .Concat(Values(user?.Regions?.Select(option => option.Name)
                .Where(name => !geo.Regions.ContainsKey(geo.ResolveRegion(name))) ?? []))
            .Concat(edits.SelectMany(edit => edit.Research?.RegionTokens ?? [])
                .Select(value => geo.ResolveRegion(value))
                .Select(value => new GenrePickerOption(value, value)));
        var places = geo.Places
            .Select(pair => new GenrePickerOption(pair.Key, pair.Value.Name))
            .Concat(UserOptions(user?.Places))
            .Concat(edits.SelectMany(edit => edit.Research?.Places ?? [])
                .Select(value => new GenrePickerOption(value, value)));
        var countries = geo.Countries
            .Select(pair => new GenrePickerOption(pair.Key, pair.Value, LinkedValues: geo.RegionsForCountry(pair.Key)))
            .Concat(UserOptions(user?.Countries))
            .Concat(edits.SelectMany(edit => edit.Research?.Countries ?? [])
                .Select(value => geo.ResolveCountry(value))
                .Select(value => new GenrePickerOption(value, value)));

        return new GenrePickerOptions(
            parents,
            Values(aliasValues),
            Statuses,
            Values(labels),
            EraValues(eras),
            Dedup(regions),
            Dedup(places),
            Dedup(countries));
    }

    /// <summary>
    /// Returns the first value a save cannot accept, or null when the edit is
    /// valid. An empty string is allowed for research fields: it clears a note.
    /// </summary>
    public static string? FirstInvalidValue(
        IReadOnlyList<PersonalGenreTermEdit> edits,
        GenrePickerOptions options)
    {
        var parentIds = options.Parents.Select(option => option.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var aliases = options.Aliases.Select(option => option.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var statuses = options.Statuses.Select(option => option.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var labels = options.Labels.Select(option => option.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var eras = options.Eras.Select(option => option.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Older edits name an era by its research wording. Keep those spellings
        // valid so a user is not blocked from saving an unrelated row edit.
        foreach (var era in DeezSpoTag.Services.Genre.ResearchedGenreCatalog.Current.Terms
                     .Select(term => term.Research?.Era).Where(era => era is not null))
        {
            eras.Add(GenreAssociationCleaner.CanonicalEraLabel(era));
            eras.Add(GenreAssociationCleaner.CleanEraLabel(era!.Label));
            if (!string.IsNullOrWhiteSpace(era.PreviousLabel))
            {
                eras.Add(era.PreviousLabel);
            }
        }
        var geo = GenreResearchGeoCatalog.Current;
        var regions = options.Regions.SelectMany(option => new[] { option.Value, option.Label })
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Locations are stored as display names, while the geo catalog offers
        // slugs. Both must validate so a row with shipped places can be saved.
        var places = options.Places.SelectMany(option => new[] { option.Value, option.Label })
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var countries = options.Countries.SelectMany(option => new[] { option.Value, option.Label })
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var edit in edits)
        {
            foreach (var id in edit.ParentIds ?? [])
            {
                if (!string.IsNullOrWhiteSpace(id) && !parentIds.Contains(id))
                {
                    return $"Parent '{id}' is not in the taxonomy. Add it as a term first.";
                }
            }

            foreach (var alias in edit.Aliases ?? [])
            {
                if (!string.IsNullOrWhiteSpace(alias) && !aliases.Contains(alias))
                {
                    return $"Alias '{alias}' is not a known spelling. Add it to the vocabulary first.";
                }
            }

            var research = edit.Research;
            if (research is null)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(research.Status) && !statuses.Contains(research.Status))
            {
                return $"Research status '{research.Status}' is not a known status.";
            }
            var cleanLabels = research.Labels is { Count: > 0 }
                ? research.Labels
                : GenreAssociationCleaner.CleanLabels(research.Label);
            foreach (var label in cleanLabels)
            {
                if (!string.IsNullOrWhiteSpace(label) && !labels.Contains(label))
                {
                    return $"Research label '{label}' is not in the vocabulary. Add it first.";
                }
            }

            var era = GenreAssociationCleaner.CleanEraLabel(research.Era);
            if (!string.IsNullOrWhiteSpace(era) && !eras.Contains(era))
            {
                return $"Research era '{era}' is not in the vocabulary. Add it first.";
            }
            foreach (var value in research.RegionTokens ?? [])
            {
                if (!string.IsNullOrWhiteSpace(value) && !regions.Contains(geo.ResolveRegion(value)))
                {
                    return $"Research region '{value}' is not in the vocabulary. Add it first.";
                }
            }
            foreach (var value in research.Places ?? [])
            {
                if (!string.IsNullOrWhiteSpace(value) && !places.Contains(value))
                {
                    return $"Place '{value}' is not in the vocabulary. Add it first.";
                }
            }
            foreach (var value in research.Countries ?? [])
            {
                if (!string.IsNullOrWhiteSpace(value) && !countries.Contains(geo.ResolveCountry(value)))
                {
                    return $"Country '{value}' is not in the vocabulary. Add it first.";
                }
            }
        }

        return null;
    }

    private static IEnumerable<GenrePickerOption> UserOptions(
        IReadOnlyList<PersonalGenreVocabularyOption>? options)
        => options?.Select(option => new GenrePickerOption(option.Slug, option.Name)) ?? [];

    private static IReadOnlyList<GenrePickerOption> Values(IEnumerable<string?> values)
        => Dedup(values
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => new GenrePickerOption(value!.Trim(), value.Trim())));

    /// <summary>
    /// Eras are a timeline, not words. Show the newest span first so the picker
    /// starts at recent years and reaches the oldest ones at the bottom. The
    /// client filters this order in place, so a search keeps the same order.
    /// </summary>
    private static IReadOnlyList<GenrePickerOption> EraValues(IEnumerable<string?> values)
        => Dedup(values
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => new GenrePickerOption(value!.Trim(), value.Trim())))
            .OrderByDescending(option => EraYear(option.Value, first: true))
            .ThenByDescending(option => EraYear(option.Value, first: false))
            .ThenBy(option => option.Label, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static int EraYear(string label, bool first)
    {
        var match = Regex.Match(first
                ? label
                : label.Contains('–') ? label[(label.IndexOf('–') + 1)..] : label,
            @"^(\d+)( BCE)?");
        if (!match.Success)
        {
            return first ? int.MinValue : int.MaxValue;
        }

        if (!first && label.EndsWith("present", StringComparison.OrdinalIgnoreCase))
        {
            return int.MaxValue;
        }

        var year = int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        return match.Groups[2].Success ? -year : year;
    }

    private static IReadOnlyList<GenrePickerOption> Dedup(IEnumerable<GenrePickerOption> options)
        => options
            .Where(option => !string.IsNullOrWhiteSpace(option.Value))
            .GroupBy(option => option.Value, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(option => option.Label, StringComparer.OrdinalIgnoreCase)
            .ToArray();
}
