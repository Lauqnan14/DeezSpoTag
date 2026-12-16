using System.Collections;
using System.Globalization;
using System.Text;
using DeezSpoTag.Web.Services.AutoTag;

namespace DeezSpoTag.Web.Services;

public partial class AutoTagService
{
    private enum DiffValueKind
    {
        Default,
        Year,
        Bpm,
        TrackNumber,
        TrackTotal,
        DiscNumber,
        DiscTotal,
        Union
    }

    private sealed record DiffFieldGroup(
        string Label,
        string? MetaKey,
        string[] Aliases,
        DiffValueKind Kind = DiffValueKind.Default,
        bool ConsumeAliases = true);

    private sealed record DiffTagEntry(string Label, List<string> Values);

    private static readonly DiffFieldGroup[] DiffMetaFieldGroups =
    [
        new("Title", AutoTagTitleKey, ["TIT2", "TITLE", "©nam", "iTunes:TITLE", "----:com.apple.iTunes:TITLE"]),
        new("Artists", AutoTagArtistsKey, ["TPE1", "ARTIST", "©ART", "iTunes:ARTIST", "iTunes:ARTISTS", "----:com.apple.iTunes:ARTIST", "----:com.apple.iTunes:ARTISTS"]),
        new("Album", "album", ["TALB", "ALBUM", "©alb", "iTunes:ALBUM", "----:com.apple.iTunes:ALBUM"]),
        new("Album Artists", "albumArtists", ["TPE2", "ALBUMARTIST", "ALBUM ARTIST", "aART", "iTunes:ALBUMARTIST", "iTunes:ALBUM ARTIST", "----:com.apple.iTunes:ALBUMARTIST", "----:com.apple.iTunes:ALBUM ARTIST"]),
        new("Composers", "composers", ["TCOM", "COMPOSER", "©wrt", "iTunes:COMPOSER", "----:com.apple.iTunes:COMPOSER"]),
        new("Track #", "trackNumber", ["TRCK", "TRACK", "TRACKNUMBER", "trkn", "iTunes:TRACK", "----:com.apple.iTunes:TRACK"], DiffValueKind.TrackNumber),
        new("Track Total", "trackTotal", ["TRCK", "TRACK", "TRACKNUMBER", "trkn", "iTunes:TRACK", "----:com.apple.iTunes:TRACK"], DiffValueKind.TrackTotal),
        new("Release Type", "releaseType", []),
        new("Disc #", "discNumber", ["TPOS", "DISC", "DISCNUMBER", "disk", "iTunes:DISC", "----:com.apple.iTunes:DISC"], DiffValueKind.DiscNumber),
        new("Disc Total", "discTotal", ["TPOS", "DISC", "DISCNUMBER", "disk", "iTunes:DISC", "----:com.apple.iTunes:DISC"], DiffValueKind.DiscTotal),
        new("Genres", "genres", ["TCON", "GENRE", "©gen", "iTunes:GENRE", "----:com.apple.iTunes:GENRE"]),
        new("BPM", "bpm", ["TBPM", "BPM", "tmpo", "iTunes:BPM", "----:com.apple.iTunes:BPM"], DiffValueKind.Bpm),
        new("Rating", "rating", []),
        new("Year", "year", ["TDRC", "TYER", "DATE", "YEAR", "©day", "iTunes:DATE", "iTunes:YEAR", "----:com.apple.iTunes:DATE", "----:com.apple.iTunes:YEAR"], DiffValueKind.Year),
        new("Key", "key", ["TKEY", "INITIALKEY", "KEY", "iTunes:KEY", "----:com.apple.iTunes:KEY"]),
        new("ISRC", "isrc", ["TSRC", "ISRC", "iTunes:ISRC", "----:com.apple.iTunes:ISRC"]),
        new("Has Artwork", "hasArtwork", []),
        new("Artwork Description", "artworkDescription", []),
        new("Artwork Type", "artworkType", [])
    ];

    private static readonly DiffFieldGroup DiffStyleFieldGroup = new(
        "Style",
        null,
        [.. GenreSemanticTagIo.StylePhysicalFields.StandardNames, "iTunes:STYLE", "----:com.apple.iTunes:STYLE"],
        DiffValueKind.Union);

    private static readonly DiffFieldGroup DiffMoodFieldGroup = new(
        "Mood",
        null,
        ["TMOO", "MOOD", "iTunes:MOOD", "----:com.apple.iTunes:MOOD"],
        DiffValueKind.Union);

    private static List<AutoTagDiffRow> BuildDiffRows(
        AutoTagTagSnapshot? before,
        AutoTagTagSnapshot? after,
        IReadOnlyDictionary<string, string>? retainedSources)
    {
        var retained = retainedSources is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(retainedSources, StringComparer.OrdinalIgnoreCase);
        var beforeTags = NormalizeDiffTagMap(before);
        var afterTags = NormalizeDiffTagMap(after);
        var consumed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rows = new List<AutoTagDiffRow>();

        foreach (var group in DiffMetaFieldGroups)
        {
            AddDiffFieldGroupRow(group, before, after, beforeTags, afterTags, retained, consumed, rows);
        }

        AddDiffFieldGroupRow(DiffStyleFieldGroup, before, after, beforeTags, afterTags, retained, consumed, rows);
        AddDiffFieldGroupRow(DiffMoodFieldGroup, before, after, beforeTags, afterTags, retained, consumed, rows);
        AddItunesTrackIdDiffRow(beforeTags, afterTags, retained, consumed, rows);
        AddRemainingDiffTagRows(beforeTags, afterTags, retained, consumed, rows);

        return rows;
    }

    private static void PopulateDiffRows(
        AutoTagTagDiff selected,
        AutoTagPlatformDiffSnapshot? stageStep,
        IReadOnlyList<AutoTagPlatformDiffSnapshot>? stageSteps)
    {
        // A comparison needs both snapshots. A lone snapshot is labeled as such
        // by the popup and must never be turned into additions or removals.
        selected.Rows = selected.Before is null || selected.After is null
            ? []
            : BuildDiffRows(selected.Before, selected.After, selected.RetainedSources);
        selected.StagePlatform = stageStep?.Platform;
        // The step comparison is only honest when it uses that step's own
        // before/after snapshots. Substituting a neighbouring snapshot would
        // attribute an intervening change to the wrong stage.
        selected.StageAvailable = stageStep?.Before != null && stageStep.After != null;
        if (!selected.StageAvailable)
        {
            selected.StageRows = [];
            return;
        }

        var stageRetained = ComputeRetainedSources(
            stageStep!.Before!,
            stageStep.After!,
            stageSteps ?? selected.PlatformDiffs ?? []);
        selected.StageRows = BuildDiffRows(stageStep.Before, stageStep.After, stageRetained);
    }

    private static List<AutoTagDiffRow> CloneDiffRows(IReadOnlyList<AutoTagDiffRow>? rows)
        => (rows ?? []).Select(row => new AutoTagDiffRow
        {
            Label = row.Label,
            Before = row.Before,
            After = row.After,
            RetainedSource = row.RetainedSource,
            BeforeDetail = row.BeforeDetail,
            AfterDetail = row.AfterDetail
        }).ToList();

    private static Dictionary<string, DiffTagEntry> NormalizeDiffTagMap(AutoTagTagSnapshot? snapshot)
    {
        var map = new Dictionary<string, DiffTagEntry>(StringComparer.OrdinalIgnoreCase);
        if (snapshot?.Tags is null)
        {
            return map;
        }

        foreach (var (key, values) in snapshot.Tags)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            var cleaned = (values ?? [])
                .Select(value => value?.Trim() ?? string.Empty)
                .Where(value => value.Length > 0)
                .ToList();
            map[key.Trim()] = new DiffTagEntry(key.Trim(), cleaned);
        }

        return map;
    }

    private static void AddDiffFieldGroupRow(
        DiffFieldGroup group,
        AutoTagTagSnapshot? before,
        AutoTagTagSnapshot? after,
        Dictionary<string, DiffTagEntry> beforeTags,
        Dictionary<string, DiffTagEntry> afterTags,
        IReadOnlyDictionary<string, string> retainedSources,
        HashSet<string> consumed,
        List<AutoTagDiffRow> rows)
    {
        var beforePrimary = GetDiffPrimaryParts(group, before, beforeTags);
        var afterPrimary = GetDiffPrimaryParts(group, after, afterTags);
        var beforeCanonical = CanonicalizeDiffParts(group.Kind, beforePrimary.Parts, beforePrimary.FromAlias);
        var afterCanonical = CanonicalizeDiffParts(group.Kind, afterPrimary.Parts, afterPrimary.FromAlias);
        var beforeDetail = group.Kind == DiffValueKind.Union
            ? null
            : BuildDiffAliasDetail(group, beforeTags, beforePrimary.Parts);
        var afterDetail = group.Kind == DiffValueKind.Union
            ? null
            : BuildDiffAliasDetail(group, afterTags, afterPrimary.Parts);
        // Canonicalization (year, BPM) can hide a real raw change — a full date
        // whose year did not move, a BPM re-scaled. Those kinds also compare the
        // raw alias values so the change stays visible on the merged row.
        var comparesRawAliases = group.Kind is DiffValueKind.Year or DiffValueKind.Bpm;
        var beforeRawSignature = comparesRawAliases ? BuildDiffRawAliasSignature(group, beforeTags) : null;
        var afterRawSignature = comparesRawAliases ? BuildDiffRawAliasSignature(group, afterTags) : null;

        if (group.ConsumeAliases)
        {
            foreach (var alias in group.Aliases)
            {
                consumed.Add(alias);
            }
        }

        if (string.Equals(beforeCanonical, afterCanonical, StringComparison.Ordinal)
            && string.Equals(beforeDetail, afterDetail, StringComparison.Ordinal)
            && string.Equals(beforeRawSignature, afterRawSignature, StringComparison.Ordinal))
        {
            return;
        }

        rows.Add(new AutoTagDiffRow
        {
            Label = group.Label,
            Before = FormatDiffParts(beforePrimary.Parts),
            After = FormatDiffParts(afterPrimary.Parts),
            BeforeDetail = beforeDetail,
            AfterDetail = afterDetail,
            RetainedSource = ResolveDiffRetainedSource(group, retainedSources)
        });
    }

    private static (List<string> Parts, bool FromAlias) GetDiffPrimaryParts(
        DiffFieldGroup group,
        AutoTagTagSnapshot? snapshot,
        Dictionary<string, DiffTagEntry> tags)
    {
        if (group.Kind == DiffValueKind.Union)
        {
            return (CollectUnionDiffParts(group.Aliases, tags), FromAlias: true);
        }

        if (group.MetaKey is not null)
        {
            var metaParts = ToDiffDisplayParts(GetMetaFieldValue(snapshot, group.MetaKey));
            if (metaParts.Count > 0)
            {
                return (metaParts, FromAlias: false);
            }
        }

        foreach (var alias in group.Aliases)
        {
            if (!tags.TryGetValue(alias, out var entry) || entry.Values.Count == 0)
            {
                continue;
            }

            var parts = group.Kind is DiffValueKind.TrackNumber or DiffValueKind.DiscNumber
                ? ParseDiffPositionPart(entry.Values[0], number: true)
                : group.Kind is DiffValueKind.TrackTotal or DiffValueKind.DiscTotal
                    ? ParseDiffPositionPart(entry.Values[0], number: false)
                    : entry.Values;
            return (parts, FromAlias: true);
        }

        return ([], FromAlias: true);
    }

    private static List<string> CollectUnionDiffParts(
        IEnumerable<string> aliases,
        Dictionary<string, DiffTagEntry> tags)
    {
        var parts = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var alias in aliases)
        {
            if (!tags.TryGetValue(alias, out var entry))
            {
                continue;
            }

            foreach (var value in entry.Values)
            {
                if (seen.Add(value))
                {
                    parts.Add(value);
                }
            }
        }

        return parts;
    }

    private static string? BuildDiffAliasDetail(
        DiffFieldGroup group,
        Dictionary<string, DiffTagEntry> tags,
        List<string> primaryParts)
    {
        var primaryCanonical = CanonicalizeDiffParts(group.Kind, primaryParts, fromAlias: false);
        var primaryRaw = string.Join("\u001f", primaryParts);
        var details = new List<string>();
        foreach (var alias in group.Aliases)
        {
            if (!tags.TryGetValue(alias, out var entry) || entry.Values.Count == 0)
            {
                continue;
            }

            var aliasParts = group.Kind is DiffValueKind.TrackNumber or DiffValueKind.DiscNumber
                ? ParseDiffPositionPart(entry.Values[0], number: true)
                : group.Kind is DiffValueKind.TrackTotal or DiffValueKind.DiscTotal
                    ? ParseDiffPositionPart(entry.Values[0], number: false)
                    : entry.Values;
            // Year and BPM canonicalize toward the meta field (a year out of a
            // full date, digits out of "128.5 BPM"). The raw disagreement is the
            // signal, so those kinds compare the untouched values instead.
            var aliasReference = group.Kind is DiffValueKind.Year or DiffValueKind.Bpm
                ? string.Join("\u001f", aliasParts)
                : CanonicalizeDiffParts(group.Kind, aliasParts, fromAlias: true);
            var primaryReference = group.Kind is DiffValueKind.Year or DiffValueKind.Bpm
                ? primaryRaw
                : primaryCanonical;
            if (!string.Equals(aliasReference, primaryReference, StringComparison.Ordinal))
            {
                details.Add($"{entry.Label}: {FormatDiffParts(entry.Values)}");
            }
        }

        return details.Count == 0 ? null : string.Join("; ", details);
    }

    private static string BuildDiffRawAliasSignature(
        DiffFieldGroup group,
        Dictionary<string, DiffTagEntry> tags)
    {
        var signature = new StringBuilder();
        foreach (var alias in group.Aliases)
        {
            if (!tags.TryGetValue(alias, out var entry) || entry.Values.Count == 0)
            {
                continue;
            }

            signature.Append(alias)
                .Append('=')
                .Append(string.Join("|", entry.Values))
                .Append('\u001f');
        }

        return signature.ToString();
    }

    private static void AddItunesTrackIdDiffRow(
        Dictionary<string, DiffTagEntry> beforeTags,
        Dictionary<string, DiffTagEntry> afterTags,
        IReadOnlyDictionary<string, string> retainedSources,
        HashSet<string> consumed,
        List<AutoTagDiffRow> rows)
    {
        // The dump may surface an MP4 freeform box under its namespaced display
        // key, so the merge recognizes the bare alias plus both namespaced
        // spellings of every family member.
        var aliases = AutoTagIdentityTags.ResolveFamily("itunes", ProviderIdentityField.TrackId)
            .CleanupNames
            .SelectMany(name => new[] { name, $"iTunes:{name}", $"----:com.apple.iTunes:{name}" })
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        foreach (var alias in aliases)
        {
            consumed.Add(alias);
        }

        var (beforeParts, beforeDetail) = GetItunesTrackIdSide(aliases, beforeTags);
        var (afterParts, afterDetail) = GetItunesTrackIdSide(aliases, afterTags);
        var beforeCanonical = string.Join("\u001f", beforeParts);
        var afterCanonical = string.Join("\u001f", afterParts);
        if (string.Equals(beforeCanonical, afterCanonical, StringComparison.Ordinal)
            && string.Equals(beforeDetail, afterDetail, StringComparison.Ordinal))
        {
            return;
        }

        rows.Add(new AutoTagDiffRow
        {
            Label = "iTunes Track ID",
            Before = FormatDiffParts(beforeParts),
            After = FormatDiffParts(afterParts),
            BeforeDetail = beforeDetail,
            AfterDetail = afterDetail,
            RetainedSource = ResolveDiffRetainedSource(
                new DiffFieldGroup("iTunes Track ID", null, aliases),
                retainedSources)
        });
    }

    private static (List<string> Parts, string? Detail) GetItunesTrackIdSide(
        IEnumerable<string> aliases,
        Dictionary<string, DiffTagEntry> tags)
    {
        var entries = aliases
            .Select(alias => tags.TryGetValue(alias, out var entry) && entry.Values.Count > 0 ? entry : null)
            .OfType<DiffTagEntry>()
            .ToList();
        if (entries.Count == 0)
        {
            return ([], null);
        }

        // Every distinct value the container carries must survive the merge: an
        // extra ID under one key is data, not noise, and its removal or addition
        // is a change the popup has to show. The same ID held by two aliases is
        // one ID, so a key-only rename with both copies collapsing into one
        // produces no false change.
        var parts = new List<string>();
        var seenValues = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            foreach (var value in entry.Values)
            {
                if (seenValues.Add(value))
                {
                    parts.Add(value);
                }
            }
        }

        var primaryValues = entries[0].Values.Distinct(StringComparer.Ordinal).ToList();
        var details = entries.Skip(1)
            .Where(entry => !entry.Values.Distinct(StringComparer.Ordinal).SequenceEqual(primaryValues, StringComparer.Ordinal))
            .Select(entry => $"{entry.Label}: {string.Join(", ", entry.Values)}")
            .ToList();
        return (parts, details.Count == 0 ? null : string.Join("; ", details));
    }

    private static void AddRemainingDiffTagRows(
        Dictionary<string, DiffTagEntry> beforeTags,
        Dictionary<string, DiffTagEntry> afterTags,
        IReadOnlyDictionary<string, string> retainedSources,
        HashSet<string> consumed,
        List<AutoTagDiffRow> rows)
    {
        var keys = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in beforeTags.Keys.Concat(afterTags.Keys))
        {
            if (seen.Add(key))
            {
                keys.Add(key);
            }
        }

        foreach (var key in keys)
        {
            if (consumed.Contains(key))
            {
                continue;
            }

            var beforeEntry = beforeTags.TryGetValue(key, out var beforeValue) ? beforeValue : null;
            var afterEntry = afterTags.TryGetValue(key, out var afterValue) ? afterValue : null;
            var beforeParts = beforeEntry?.Values ?? [];
            var afterParts = afterEntry?.Values ?? [];
            if (string.Equals(
                    string.Join("\u001f", beforeParts),
                    string.Join("\u001f", afterParts),
                    StringComparison.Ordinal))
            {
                continue;
            }

            rows.Add(new AutoTagDiffRow
            {
                Label = $"Tag: {afterEntry?.Label ?? beforeEntry?.Label ?? key}",
                Before = FormatDiffParts(beforeParts),
                After = FormatDiffParts(afterParts),
                RetainedSource = retainedSources.TryGetValue($"tag:{key.ToLowerInvariant()}", out var source)
                    ? source
                    : null
            });
        }
    }

    private static string? ResolveDiffRetainedSource(
        DiffFieldGroup group,
        IReadOnlyDictionary<string, string> retainedSources)
    {
        if (group.MetaKey is not null
            && retainedSources.TryGetValue(group.MetaKey, out var metaSource)
            && !string.IsNullOrWhiteSpace(metaSource))
        {
            return metaSource;
        }

        foreach (var alias in group.Aliases)
        {
            if (retainedSources.TryGetValue($"tag:{alias.ToLowerInvariant()}", out var source)
                && !string.IsNullOrWhiteSpace(source))
            {
                return source;
            }
        }

        return null;
    }

    private static List<string> ToDiffDisplayParts(object? value)
    {
        if (value is null)
        {
            return [];
        }

        if (value is bool boolean)
        {
            return [boolean ? "Yes" : "No"];
        }

        if (value is string text)
        {
            var trimmed = text.Trim();
            return trimmed.Length == 0 ? [] : [trimmed];
        }

        if (value is IEnumerable<string> strings)
        {
            return strings
                .Select(item => item?.Trim() ?? string.Empty)
                .Where(item => item.Length > 0)
                .ToList();
        }

        if (value is IEnumerable enumerable)
        {
            return enumerable
                .Cast<object?>()
                .Select(item => Convert.ToString(item, CultureInfo.InvariantCulture)?.Trim() ?? string.Empty)
                .Where(item => item.Length > 0)
                .ToList();
        }

        var formatted = Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;
        return formatted.Length == 0 ? [] : [formatted];
    }

    private static string CanonicalizeDiffParts(DiffValueKind kind, List<string> parts, bool fromAlias)
    {
        if (!fromAlias || kind == DiffValueKind.Default || kind == DiffValueKind.Union)
        {
            return string.Join("\u001f", parts);
        }

        var canonical = kind switch
        {
            DiffValueKind.Year => parts.Select(CanonicalizeDiffYearPart).ToList(),
            DiffValueKind.Bpm => parts.Select(CanonicalizeDiffBpmPart).ToList(),
            _ => parts
        };
        return string.Join("\u001f", canonical);
    }

    private static string CanonicalizeDiffYearPart(string value)
    {
        var trimmed = value.Trim();
        return trimmed.Length >= 4 && trimmed[..4].All(char.IsDigit)
            ? trimmed[..4]
            : trimmed;
    }

    private static string CanonicalizeDiffBpmPart(string value)
    {
        var trimmed = value.Trim();
        var digits = new string(trimmed.TakeWhile(char.IsDigit).ToArray());
        return digits.Length > 0 && int.TryParse(digits, out var parsed)
            ? parsed.ToString(CultureInfo.InvariantCulture)
            : trimmed;
    }

    private static List<string> ParseDiffPositionPart(string value, bool number)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 0)
        {
            return [];
        }

        var parts = trimmed.Split('/', 2);
        var candidate = (number ? parts[0] : parts.Length > 1 ? parts[1] : string.Empty).Trim();
        return uint.TryParse(candidate, out var parsed)
            ? [parsed.ToString(CultureInfo.InvariantCulture)]
            : [];
    }

    private static string FormatDiffParts(IEnumerable<string> parts)
    {
        var values = parts
            .Select(part => part?.Trim() ?? string.Empty)
            .Where(part => part.Length > 0)
            .ToList();
        return values.Count == 0 ? "--" : string.Join(", ", values);
    }
}
