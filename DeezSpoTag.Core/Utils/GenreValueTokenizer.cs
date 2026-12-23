namespace DeezSpoTag.Core.Utils;

/// <summary>
/// Splits a metadata value into the musical terms it actually contains.
///
/// A separator character is not proof of multiple terms. The whole value is
/// asked first, through <paramref name="isAtomic"/>, whether it is one known
/// term. Only container value separators (comma and semicolon) split a value.
/// Ampersand, slash and "and" are part of a composite genre and are kept whole
/// for Genre Intelligence to record as a user-decision proposal.
/// </summary>
public static class GenreValueTokenizer
{
    /// <summary>
    /// Storage context for one container field: the file extension that decides
    /// the container's list encoding, the configured separator the writer joined
    /// values with, and a recognizer for one literal stored name.
    /// </summary>
    public readonly record struct StorageDecodingContext(
        string? Extension,
        string? Separator,
        Func<string, bool>? IsAtomic = null);

    /// <summary>
    /// Decodes one stored metadata string into the values the container holds.
    ///
    /// This is storage knowledge only. Container list separators (and the
    /// configured separator the writer joined with) are split, while a value the
    /// atomic recognizer accepts is kept whole. Genre Intelligence aliases,
    /// blocklists and composite decisions are not applied here.
    /// </summary>
    public static List<string> DecodeStorageList(string? value, StorageDecodingContext context)
    {
        var output = new List<string>();
        if (string.IsNullOrWhiteSpace(value))
        {
            return output;
        }

        var separators = StorageSeparators(context.Extension, context.Separator);
        foreach (var piece in value.Split('\0', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var trimmed = piece.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (context.IsAtomic?.Invoke(trimmed) == true || separators.Count == 0)
            {
                output.Add(trimmed);
                continue;
            }

            SplitStoragePiece(trimmed, separators, context.IsAtomic, output);
        }

        return output;
    }

    /// <summary>
    /// Separator texts that denote several stored values in this container.
    /// </summary>
    /// <remarks>
    /// A semicolon marks multiple stored terms in every container. ID3 and MP4
    /// additionally store several values in one comma-joined string. The
    /// configured separator is how this writer joined the values it saved, so it
    /// is storage evidence too; a whitespace-only separator is ignored because
    /// splitting on it would tear every name apart.
    /// </remarks>
    private static List<string> StorageSeparators(string? extension, string? separator)
    {
        var output = new List<string>();
        Add(";");
        var name = (extension ?? string.Empty).Trim().TrimStart('.').ToLowerInvariant();
        if (name is "mp3" or "m4a" or "mp4" or "m4b" or "m4p" or "aac")
        {
            Add(",");
        }

        Add(separator);
        return output;

        void Add(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)
                || candidate.All(character => character == '\0')
                || output.Contains(candidate, StringComparer.Ordinal))
            {
                return;
            }

            output.Add(candidate);
        }
    }

    /// <summary>
    /// Splits one stored value and rejoins neighbouring segments when the
    /// rejoined text is one known literal name. Longest match wins, so
    /// "Folk, World, & Country, Rock" keeps the comma-bearing name and Rock
    /// instead of tearing the name into fragments at every comma.
    /// </summary>
    private static void SplitStoragePiece(
        string piece,
        IReadOnlyList<string> separators,
        Func<string, bool>? isAtomic,
        List<string> output)
    {
        var segments = new List<string>();
        var joins = new List<string>();
        var position = 0;
        while (position < piece.Length)
        {
            var matchIndex = -1;
            string? matchSeparator = null;
            foreach (var separator in separators)
            {
                var index = piece.IndexOf(separator, position, StringComparison.Ordinal);
                if (index < 0)
                {
                    continue;
                }

                if (matchIndex < 0
                    || index < matchIndex
                    || (index == matchIndex && separator.Length > matchSeparator!.Length))
                {
                    matchIndex = index;
                    matchSeparator = separator;
                }
            }

            if (matchIndex < 0 || matchSeparator is null)
            {
                break;
            }

            segments.Add(piece[position..matchIndex]);
            joins.Add(matchSeparator);
            position = matchIndex + matchSeparator.Length;
        }

        segments.Add(piece[position..]);

        var start = 0;
        while (start < segments.Count)
        {
            var end = start + 1;
            if (isAtomic is not null)
            {
                for (var candidateEnd = segments.Count; candidateEnd > start + 1; candidateEnd--)
                {
                    if (isAtomic(JoinSegments(segments, joins, start, candidateEnd)))
                    {
                        end = candidateEnd;
                        break;
                    }
                }
            }

            var decoded = JoinSegments(segments, joins, start, end).Trim();
            if (decoded.Length > 0)
            {
                output.Add(decoded);
            }

            start = end;
        }
    }

    private static string JoinSegments(List<string> segments, List<string> joins, int start, int endExclusive)
    {
        if (endExclusive - start == 1)
        {
            return segments[start];
        }

        var builder = new System.Text.StringBuilder();
        builder.Append(segments[start]);
        for (var index = start; index < endExclusive - 1; index++)
        {
            builder.Append(joins[index]);
            builder.Append(segments[index + 1]);
        }

        return builder.ToString();
    }

    /// <summary>
    /// Expands one raw metadata value.
    /// </summary>
    /// <param name="value">The value as the container returned it.</param>
    /// <param name="extension">File extension, including the leading dot. Null uses Vorbis rules.</param>
    /// <param name="normalizationEnabled">
    /// When true, slash and comma are allowed to separate values that were not
    /// recognized whole. When false, only the container's real multi-value
    /// encoding is split.
    /// </param>
    /// <param name="isAtomic">
    /// Returns true when the complete string is one term and must not be split.
    /// A null recognizer treats nothing as atomic.
    /// </param>
    public static List<string> Tokenize(
        string? value,
        string? extension,
        bool normalizationEnabled,
        Func<string, bool>? isAtomic = null)
    {
        var output = new List<string>();
        if (string.IsNullOrWhiteSpace(value))
        {
            return output;
        }

        // An explicit stack tokenizes every segment. Recursion previously stopped
        // after eight levels and emitted the remaining tail verbatim, which left
        // long lists unclassifiable and unfilterable. Each segment is strictly
        // shorter than the value it came from, so this loop always terminates.
        var pieces = value.Split('\0', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var pending = new Stack<string>(pieces.Length);
        for (var index = pieces.Length - 1; index >= 0; index--)
        {
            pending.Push(pieces[index]);
        }

        while (pending.Count > 0)
        {
            var trimmed = pending.Pop().Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            // The whole value is offered to the recognizer before any separator
            // is considered, so comma-containing names and composites stay whole.
            if (isAtomic?.Invoke(trimmed) == true)
            {
                output.Add(trimmed);
                continue;
            }

            // Split only container-level value separators. Ampersand, slash and
            // the word "and" join a composite genre; they are preserved so Genre
            // Intelligence can record the composite for a user decision instead of
            // silently guessing which terms it contains.
            var split = false;
            foreach (var separators in SeparatorGroups(extension, normalizationEnabled))
            {
                var index = trimmed.IndexOfAny(separators);
                if (index < 0)
                {
                    continue;
                }
                // Push the right segment first so the left one is emitted first.
                pending.Push(trimmed[(index + 1)..]);
                pending.Push(trimmed[..index]);
                split = true;
                break;
            }

            if (!split)
            {
                output.Add(trimmed);
            }
        }

        return output;
    }

    /// <summary>
    /// Separators that denote multiple stored values for this container.
    /// </summary>
    /// <remarks>
    /// ID3 and MP4 store several values in one string, so comma and semicolon are
    /// decoded even when normalization is off. A Vorbis comment is already one
    /// value; a semicolon still marks multiple terms, and a comma is only a
    /// separator when normalization is on, because a comma is legal inside one
    /// Vorbis value. Composite markers such as ampersand, slash and "and" are not
    /// value separators. They remain in the observation so a composite that is
    /// not in the taxonomy can be proposed to the user.
    /// </remarks>
    private static char[][] SeparatorGroups(string? extension, bool normalizationEnabled)
    {
        var name = (extension ?? string.Empty).Trim().TrimStart('.').ToLowerInvariant();
        var joinedContainer = name is "mp3" or "m4a" or "mp4" or "m4b" or "m4p" or "aac";
        if (joinedContainer)
        {
            return [[','], [';']];
        }

        return normalizationEnabled
            ? [[';'], [',']]
            : [[';']];
    }
}
