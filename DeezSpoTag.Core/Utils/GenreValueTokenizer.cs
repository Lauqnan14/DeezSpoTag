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
