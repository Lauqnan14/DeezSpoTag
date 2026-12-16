using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DeezSpoTag.Core.Models;
using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Core.Security;
using DeezSpoTag.Core.Utils;
using DeezSpoTag.Services.Apple;
using DeezSpoTag.Services.Download.Apple;
using DeezSpoTag.Services.Download.Identity;
using DeezSpoTag.Services.Download.Shared;
using DeezSpoTag.Services.Download.Shared.Utils;
using DeezSpoTag.Services.Download.Utils;
using DeezSpoTag.Services.Settings;
using DeezSpoTag.Services.Library;
using DeezSpoTag.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using TagLib;
using IOFile = System.IO.File;
using DownloadLyricsService = DeezSpoTag.Services.Download.Utils.LyricsService;
using LyricsProviderRegistry = DeezSpoTag.Services.Download.Utils.LyricsProviderRegistry;

namespace DeezSpoTag.Web.Services.AutoTag;

public sealed partial class LocalAutoTagRunner : IAutoTagRunner
{

    private static readonly string[] CombinedCreditBucketKeys = [InvolvedPeopleTag, InvolvedPeopleRawTag];

    private static readonly ProviderIdentityField[] IdentityReturnedFields =
    [
        ProviderIdentityField.TrackId,
        ProviderIdentityField.AlbumId,
        ProviderIdentityField.ReleaseId,
        ProviderIdentityField.ArtistId,
        ProviderIdentityField.AlbumArtistId,
        ProviderIdentityField.Url
    ];

    private static HashSet<SupportedTag> ResolveReturnedEligibleTags(
        AutoTagTrack track,
        ProviderTagPlan plan,
        ProviderIdentityPayload? providerIdentity)
    {
        var identityTags = IdentityReturnedFields
            .Select(field => AutoTagIdentityTags.ResolveFamily("unknown", field).SupportedTag)
            .ToHashSet();
        var returned = CollectTrackReturnedTags(track, plan, identityTags);
        AddConfirmedIdentityTags(returned, providerIdentity, plan);
        return returned;
    }

    private static HashSet<SupportedTag> CollectTrackReturnedTags(
        AutoTagTrack track,
        ProviderTagPlan plan,
        HashSet<SupportedTag> identityTags)
        => CollectAutoTagTags(track)
            .Select(tag => SupportedTagMap.TryGetValue(tag, out var mapped) ? (SupportedTag?)mapped : null)
            .Where(tag => tag.HasValue && plan.Eligible.Contains(tag.Value))
            .Select(tag => tag ?? default)
            // Provider identity is decided by the immutable provider payload, never by
            // a mutated track value or by whichever alias happens to exist on disk.
            .Where(tag => !identityTags.Contains(tag) && tag != SupportedTag.RecordingId)
            .ToHashSet();

    private static void AddConfirmedIdentityTags(
        HashSet<SupportedTag> returned,
        ProviderIdentityPayload? providerIdentity,
        ProviderTagPlan plan)
    {
        if (providerIdentity is not { IsNativeProviderResult: true })
        {
            return;
        }

        foreach (var field in IdentityReturnedFields)
        {
            if (string.IsNullOrWhiteSpace(providerIdentity.ValueFor(field)))
            {
                continue;
            }

            var family = AutoTagIdentityTags.ResolveFamily(providerIdentity.ProviderId, field);
            if (plan.Eligible.Contains(family.SupportedTag))
            {
                returned.Add(family.SupportedTag);
            }
        }

        if (!string.IsNullOrWhiteSpace(providerIdentity.TrackId)
            && plan.Eligible.Contains(SupportedTag.RecordingId))
        {
            returned.Add(SupportedTag.RecordingId);
        }
    }

    private static string? TryResolveProspectiveAlbumDirectory(AutoTagFileRunContext context, AutoTagTrack track)
    {
        if (context.Plan.Config.MaterializeToTemplatePath != true)
        {
            return null;
        }

        try
        {
            var separator = ResolveArtistSeparator(context.Plan.Config, context.File);
            var coreTrack = BuildCoreTrack(
                track,
                separator,
                context.Plan.TagSettings.SingleAlbumArtist,
                context.Plan.Settings);
            var pathInfo = BuildTemplatePathInfo(coreTrack, context.Plan.Settings);
            var candidate = pathInfo.CoverPath ?? pathInfo.FilePath;
            return ResolveAlbumRootDirectory(context.File, candidate);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static List<string> RewriteCreditList(
        IEnumerable<string>? credits,
        Func<string?, string>? rewriteCredit = null)
    {
        rewriteCredit ??= static value => DeezSpoTag.Services.Library.ArtistAliasGateway.ResolveCredit(value);
        return (credits ?? Array.Empty<string>())
            .Select(credit => rewriteCredit(credit) ?? string.Empty)
            .Select(static credit => credit.Trim())
            .Where(static credit => credit.Length > 0)
            .ToList();
    }

    private static List<string> ResolveArtistValues(Track coreTrack, TagSettings tagSettings)
    {
        var artists = coreTrack.Artists
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (artists.Count == 0)
        {
            return new List<string>();
        }

        if (tagSettings.SingleAlbumArtist)
        {
            var primary = coreTrack.MainArtist?.Name;
            return string.IsNullOrWhiteSpace(primary)
                ? new List<string> { artists[0] }
                : new List<string> { primary.Trim() };
        }

        if (string.Equals(tagSettings.MultiArtistSeparator, MultiArtistSeparatorDefault, StringComparison.OrdinalIgnoreCase))
        {
            return artists;
        }

        if (string.Equals(tagSettings.MultiArtistSeparator, MultiArtistSeparatorNothing, StringComparison.OrdinalIgnoreCase))
        {
            var primary = coreTrack.MainArtist?.Name;
            return string.IsNullOrWhiteSpace(primary)
                ? new List<string> { artists[0] }
                : new List<string> { primary.Trim() };
        }

        var joined = string.IsNullOrWhiteSpace(coreTrack.ArtistsString)
            ? string.Join(", ", artists)
            : coreTrack.ArtistsString;
        return new List<string> { joined };
    }

    private static void WriteTitleTag(TagWriteContext tagWriteContext, TagWriteExecutionContext context)
    {
        if (!context.EnabledTags.Contains(TitleTag) || !context.EffectiveTagSettings.Title)
        {
            return;
        }

        var titleValue = context.CoreTrack.Title;
        if (!context.Config.ShortTitle
            && !string.IsNullOrWhiteSpace(context.SourceTrack.Version)
            && !titleValue.Contains(context.SourceTrack.Version, StringComparison.OrdinalIgnoreCase))
        {
            titleValue = $"{titleValue} ({context.SourceTrack.Version})";
        }

        SetField(tagWriteContext, new TagFieldBinding("TIT2", TitleUpperTag, "©nam", SupportedTag.Title), new List<string> { titleValue });
    }

    private static void WriteVersionTag(TagWriteContext tagWriteContext, TagWriteExecutionContext context)
    {
        if (!context.EnabledTags.Contains(VersionTag) || string.IsNullOrWhiteSpace(context.SourceTrack.Version))
        {
            return;
        }

        SetField(tagWriteContext, new TagFieldBinding("TIT3", "SUBTITLE", "desc", SupportedTag.Version), new List<string> { context.SourceTrack.Version });
    }

    private static void WriteArtistTag(TagWriteContext tagWriteContext, TagWriteExecutionContext context)
    {
        if (!context.EnabledTags.Contains(ArtistTag) || !context.EffectiveTagSettings.Artist)
        {
            return;
        }

        var artistValues = ResolveArtistValues(context.CoreTrack, context.EffectiveTagSettings);
        if (artistValues.Count == 0)
        {
            return;
        }

        SetField(tagWriteContext, new TagFieldBinding("TPE1", ArtistUpperTag, "©ART", SupportedTag.Artist), artistValues);
    }

    private static void WriteArtistsTag(TagWriteContext tagWriteContext, TagWriteExecutionContext context)
    {
        if (!context.EnabledTags.Contains(ArtistsTag) || !context.EffectiveTagSettings.Artists)
        {
            return;
        }

        if (string.Equals(
                context.EffectiveTagSettings.MultiArtistSeparator,
                MultiArtistSeparatorDefault,
                StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var artists = context.CoreTrack.Artists
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (artists.Count == 0)
        {
            return;
        }

        var value = context.EffectiveTagSettings.MultiArtistSeparator switch
        {
            MultiArtistSeparatorNothing => context.CoreTrack.MainArtist?.Name ?? artists[0],
            MultiArtistSeparatorDefault => string.Join(", ", artists),
            _ when !string.IsNullOrWhiteSpace(context.CoreTrack.ArtistsString) => context.CoreTrack.ArtistsString,
            _ => string.Join(", ", artists)
        };
        SetRawIfAllowed(tagWriteContext, ArtistsTag, "ARTISTS", new List<string> { value });
    }

    private static void WriteAlbumTag(TagWriteContext tagWriteContext, TagWriteExecutionContext context)
    {
        if (!context.EnabledTags.Contains(AlbumTag) || !context.EffectiveTagSettings.Album || context.CoreTrack.Album == null)
        {
            return;
        }

        SetField(tagWriteContext, new TagFieldBinding("TALB", AlbumUpperTag, "©alb", SupportedTag.Album), new List<string> { context.CoreTrack.Album.Title });
    }

    private static void WriteKeyTag(TagWriteContext tagWriteContext, TagWriteExecutionContext context)
    {
        if (!context.EnabledTags.Contains("key") || string.IsNullOrWhiteSpace(context.SourceTrack.Key))
        {
            return;
        }

        var keyValue = context.Config.Camelot ? ToCamelot(context.SourceTrack.Key) : context.SourceTrack.Key;
        SetField(tagWriteContext, new TagFieldBinding("TKEY", "INITIALKEY", InitialKeyRawTag, SupportedTag.Key), new List<string> { keyValue });
    }

    private static void WriteBpmTag(TagWriteContext tagWriteContext, TagWriteExecutionContext context)
    {
        if (!context.EnabledTags.Contains("bpm") || !context.SourceTrack.Bpm.HasValue)
        {
            return;
        }

        SetField(tagWriteContext, new TagFieldBinding("TBPM", "BPM", "tmpo", SupportedTag.BPM), new List<string> { context.SourceTrack.Bpm.Value.ToString() });
    }

    private static void WriteLabelTag(TagWriteContext tagWriteContext, TagWriteExecutionContext context)
    {
        var values = ResolveRepeatedTagValues(context.SourceTrack.Labels, context.SourceTrack.Label);
        if (!context.EnabledTags.Contains(LabelTag) || values.Count == 0)
        {
            return;
        }

        SetField(tagWriteContext, new TagFieldBinding("TPUB", LabelUpperTag, LabelUpperTag, SupportedTag.Label), values);
    }

    /// <summary>
    /// A populated list is the full set of values. An empty list keeps the single-value
    /// field, which is all a non-MusicBrainz platform supplies.
    /// </summary>
    private static List<string> ResolveRepeatedTagValues(IReadOnlyList<string>? listed, string? single)
    {
        if (listed is { Count: > 0 })
        {
            return listed
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value.Trim())
                .ToList();
        }

        return string.IsNullOrWhiteSpace(single) ? [] : [single.Trim()];
    }

    private static void WriteAudioFeatureTag(
        TagWriteContext tagWriteContext,
        TagWriteExecutionContext context,
        string enabledTag,
        string rawTag,
        SupportedTag supportedTag,
        double? value)
    {
        if (!context.EnabledTags.Contains(enabledTag) || !value.HasValue)
        {
            return;
        }

        SetRaw(tagWriteContext, rawTag, supportedTag, new List<string> { FormatAudioFeature(value.Value) });
    }

    /// <summary>
    /// True when the final genre list equals the file's current genres exactly
    /// (same values, same casing, order-insensitive). Casing-only changes such as
    /// R&b → R&B are real repairs and must be written.
    /// </summary>
    private static bool GenreWriteAddsNothing(List<string> genres, List<string> existingGenres)
    {
        if (genres.Count != existingGenres.Count)
        {
            return false;
        }

        return genres
            .Select(value => value?.Trim() ?? string.Empty)
            .OrderBy(value => value, StringComparer.Ordinal)
            .SequenceEqual(
                existingGenres.Select(value => value?.Trim() ?? string.Empty).OrderBy(value => value, StringComparer.Ordinal),
                StringComparer.Ordinal);
    }

    private static List<string> NormalizeStyleValues(
        IEnumerable<string> values,
        string separator,
        IReadOnlyDictionary<string, string>? genreAliasMap = null,
        IEnumerable<string>? genreBlockList = null,
        bool splitComposite = false,
        Func<string, bool>? isAtomic = null,
        IReadOnlyList<GenreSpellingConventionOption>? spellingConventions = null)
    {
        var pieces = new List<string>();
        foreach (var value in values)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            var raw = value.Trim();
            var wholeKey = GenreTagAliasNormalizer.ToLookupKey(raw);
            var wholeValueIsKnown = isAtomic?.Invoke(raw) == true
                || (wholeKey.Length > 0 && genreAliasMap?.ContainsKey(wholeKey) == true);
            if (!wholeValueIsKnown)
            {
                // An empty separator is the legacy Vorbis convention where a
                // comma still separates multiple stored values.
                var effectiveSeparator = string.IsNullOrEmpty(separator) ? "," : separator;
                pieces.AddRange(raw.Split(
                    effectiveSeparator,
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            }
            else
            {
                pieces.Add(raw);
            }
        }

        // Style is the same musical vocabulary as Genre. In particular, a preferred
        // spelling containing a comma, slash, ampersand or the word "and" is one value.
        return SanitizeGenres(pieces, genreAliasMap, genreBlockList, splitComposite, isAtomic, spellingConventions);
    }

    private static void WriteReleaseDateTag(TagLib.File file, TagWriteExecutionContext context)
    {
        if (!context.EnabledTags.Contains(ReleaseDateTag) || !context.SourceTrack.ReleaseDate.HasValue)
        {
            return;
        }

        WriteDate(new DateWriteContext(
            file,
            context.Extension,
            ReleaseDateTag,
            context.SourceTrack.ReleaseDate.Value,
            SupportedTag.ReleaseDate,
            context.Config,
            context.EffectiveTagSettings.UseNullSeparator));
        MarkAttemptedIfPresent(context, file, SupportedTag.ReleaseDate);
    }

    private static void WritePublishDateTag(TagLib.File file, TagWriteExecutionContext context)
    {
        if (!context.EnabledTags.Contains(PublishDateTag) || !context.SourceTrack.PublishDate.HasValue)
        {
            return;
        }

        WriteDate(new DateWriteContext(
            file,
            context.Extension,
            PublishDateTag,
            context.SourceTrack.PublishDate.Value,
            SupportedTag.PublishDate,
            context.Config,
            context.EffectiveTagSettings.UseNullSeparator));
        MarkAttemptedIfPresent(context, file, SupportedTag.PublishDate);
    }

    private static void WriteRemixerTag(TagWriteContext tagWriteContext, TagWriteExecutionContext context)
    {
        if (SupportedTagCreditMappings.TryGetRole(RemixerTag, out var role))
            WriteCreditRoleTag(tagWriteContext, context, role);
    }

    /// <summary>The independent Style merge switch, resolved for configs that
    /// bypass normalization: an absent value inherits the Genre switch, exactly
    /// as normalization resolves it for saved profiles.</summary>
    private static bool MergeStylesEnabled(AutoTagRunnerConfig config)
        => config.MergeStyles ?? config.MergeGenres;

    /// <summary>The Mood merge switch; absent means replacement, matching the
    /// behaviour Mood had before its own switch existed.</summary>
    private static bool MergeMoodsEnabled(AutoTagRunnerConfig config)
        => config.MergeMoods ?? false;

    /// <summary>The provider's mood labels as whole labels. Structured
    /// MoodValues win; the flattened Mood string is used whole (never
    /// re-split), because a label may itself contain a separator.</summary>
    private static List<string> ResolveSourceMoodLabels(AutoTagTrack track)
    {
        var labels = (track.MoodValues ?? [])
            .Select(value => value?.Trim() ?? string.Empty)
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (labels.Count > 0)
        {
            return labels;
        }

        return string.IsNullOrWhiteSpace(track.Mood) ? [] : [track.Mood.Trim()];
    }

    /// <summary>Stored mood labels read as whole labels from one raw field.
    /// Values are split only on the container separator the writers use (and
    /// the canonical ", " mood join); a stored value equal to a known label is
    /// never split. Ambiguous legacy text therefore survives as stored rather
    /// than being guessed into fragments.</summary>
    internal static List<string> ReadStoredMoodLabels(
        TagLib.File file, string extension, string rawName, string? separator,
        IEnumerable<string>? knownLabels)
    {
        var known = knownLabels is null
            ? null
            : knownLabels
                .Select(value => value?.Trim() ?? string.Empty)
                .Where(value => value.Length > 0)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in ReadRawTagValues(file, extension, rawName))
        {
            foreach (var piece in (raw ?? string.Empty).Split('\0', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var trimmed = piece.Trim();
                if (trimmed.Length == 0)
                {
                    continue;
                }

                if (known is not null && known.Contains(trimmed))
                {
                    Add(trimmed);
                    continue;
                }

                foreach (var part in SplitMoodValue(trimmed, separator))
                {
                    Add(part);
                }
            }
        }

        return result;

        void Add(string value)
        {
            var label = value.Trim();
            if (label.Length > 0 && seen.Add(label))
            {
                result.Add(label);
            }
        }
    }

    private static IEnumerable<string> SplitMoodValue(string value, string? separator)
    {
        var parts = new List<string> { value };
        foreach (var delimiter in MoodDelimiters(separator))
        {
            var next = new List<string>();
            foreach (var part in parts)
            {
                next.AddRange(part.Split(delimiter, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            }

            parts = next;
        }

        return parts;
    }

    private static IEnumerable<string> MoodDelimiters(string? separator)
    {
        var delimiters = new List<string>();
        foreach (var candidate in new[] { separator, ", ", ";" })
        {
            if (!string.IsNullOrWhiteSpace(candidate) && !delimiters.Contains(candidate, StringComparer.Ordinal))
            {
                delimiters.Add(candidate!);
            }
        }

        return delimiters;
    }

    /// <summary>Stored values keep their order and casing; distinct incoming
    /// labels append in provider order — the same merge shape Genre uses.</summary>
    private static List<string> MergeStoredFirst(IReadOnlyList<string> stored, IReadOnlyList<string> incoming)
    {
        var merged = new List<string>(stored);
        var seen = new HashSet<string>(stored, StringComparer.OrdinalIgnoreCase);
        merged.AddRange(incoming.Where(seen.Add));
        return merged;
    }

    private static void WriteMoodTag(TagWriteContext tagWriteContext, TagWriteExecutionContext context)
    {
        if (!context.EnabledTags.Contains("mood"))
        {
            return;
        }

        var incoming = (context.RoutedMoods ?? ResolveSourceMoodLabels(context.SourceTrack))
            .Select(value => value?.Trim() ?? string.Empty)
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (incoming.Count == 0)
        {
            return;
        }

        var rawName = ResolveFieldRawName(SupportedTag.Mood, ResolveFormatName(context.Extension), context.Config);
        var stored = ReadStoredMoodLabels(tagWriteContext.File, context.Extension, rawName, context.Separator, incoming);
        var final = MergeMoodsEnabled(context.Config)
            ? MergeStoredFirst(stored, incoming)
            : incoming;

        // Strict no-op, mirroring Genre: when the result is exactly what is
        // already stored (same labels, same casing, any order) the field is
        // not touched. SetRaw still applies the overwrite guard, so merging
        // never grants permission to change a protected Mood field.
        if (GenreWriteAddsNothing(final, stored))
        {
            return;
        }

        SetRaw(tagWriteContext, rawName, SupportedTag.Mood, [string.Join(", ", final)]);
    }

    private static void WriteActivityTag(TagWriteContext tagWriteContext, TagWriteExecutionContext context)
    {
        if (!context.EnabledTags.Contains("activity") || string.IsNullOrWhiteSpace(context.SourceTrack.Activity))
        {
            return;
        }

        SetField(tagWriteContext, new TagFieldBinding("ACTIVITY", "ACTIVITY", "ACTIVITY", SupportedTag.Activity), new List<string> { context.SourceTrack.Activity });
    }

    private static void WriteDiscNumberTag(TagLib.File file, TagWriteExecutionContext context)
    {
        if (!context.EnabledTags.Contains(DiscNumberTag)
            || !context.EffectiveTagSettings.DiscNumber
            || !context.SourceTrack.DiscNumber.HasValue)
        {
            return;
        }

        SetTrackNumber(
            file,
            context,
            context.SourceTrack.DiscNumber.Value,
            ResolveFirstPositiveInt(context.SourceTrack, DiscTotalTag, DiscTotalRawTag),
            SupportedTag.DiscNumber,
            isDisc: true);
        MarkAttemptedIfPresent(context, file, SupportedTag.DiscNumber);
        MarkAttemptedIfPresent(context, file, SupportedTag.DiscTotal);
    }

    private static void WriteDiscTotalTag(TagLib.File file, TagWriteExecutionContext context)
    {
        if (!context.EnabledTags.Contains(DiscTotalTag)
            || !context.EffectiveTagSettings.DiscTotal)
        {
            return;
        }

        var total = context.SourceTrack.DiscTotal is > 0
            ? context.SourceTrack.DiscTotal
            : ResolveFirstPositiveInt(context.SourceTrack, DiscTotalTag, DiscTotalRawTag);
        if (!total.HasValue)
        {
            return;
        }

        SetDiscTotal(file, context, total.Value);
        MarkAttemptedIfPresent(context, file, SupportedTag.DiscTotal);
    }

    private static void WriteTrackNumberTag(TagLib.File file, TagWriteExecutionContext context)
    {
        if (!context.EnabledTags.Contains(TrackNumberTag)
            || !context.EffectiveTagSettings.TrackNumber
            || !context.SourceTrack.TrackNumber.HasValue)
        {
            return;
        }

        var total = context.EnabledTags.Contains(TrackTotalTag)
            && context.EffectiveTagSettings.TrackTotal
            && context.SourceTrack.TrackTotal is > 0
            ? context.SourceTrack.TrackTotal
            : null;
        SetTrackNumber(
            file,
            context,
            context.SourceTrack.TrackNumber.Value,
            total,
            SupportedTag.TrackNumber,
            isDisc: false);
        MarkAttemptedIfPresent(context, file, SupportedTag.TrackNumber);
        MarkAttemptedIfPresent(context, file, SupportedTag.TrackTotal);
    }

    private static void WriteBarcodeTag(TagWriteContext tagWriteContext, TagWriteExecutionContext context)
    {
        if (!context.EnabledTags.Contains(BarcodeTag) || !context.EffectiveTagSettings.Barcode)
        {
            return;
        }

        var values = ResolveOtherValues(context.SourceTrack, BarcodeTag, "upc", BarcodeRawTag);
        if (values.Count == 0)
        {
            return;
        }

        SetRawIfAllowed(tagWriteContext, BarcodeTag, BarcodeRawTag, values);
    }

    private static void WriteReplayGainTag(TagWriteContext tagWriteContext, TagWriteExecutionContext context)
    {
        if (!context.EnabledTags.Contains(ReplayGainTag) || !context.EffectiveTagSettings.ReplayGain)
        {
            return;
        }

        var values = ResolveOtherValues(context.SourceTrack, ReplayGainTag, ReplayGainRawTag, "gain");
        if (values.Count == 0)
        {
            return;
        }

        SetRawIfAllowed(tagWriteContext, ReplayGainTag, ReplayGainRawTag, values);
    }

    private static void WriteCopyrightTag(TagWriteContext tagWriteContext, TagWriteExecutionContext context)
    {
        if (!context.EnabledTags.Contains(CopyrightTag) || !context.EffectiveTagSettings.Copyright)
        {
            return;
        }

        var values = ResolveOtherValues(context.SourceTrack, CopyrightTag, CopyrightRawTag);
        if (values.Count == 0)
        {
            return;
        }

        SetRawIfAllowed(tagWriteContext, CopyrightTag, CopyrightRawTag, values);
    }

    private static void WriteComposerTag(TagWriteContext tagWriteContext, TagWriteExecutionContext context)
    {
        if (SupportedTagCreditMappings.TryGetRole(ComposerTag, out var role))
            WriteCreditRoleTag(tagWriteContext, context, role);
    }

    private static void WriteInvolvedPeopleTag(TagWriteContext tagWriteContext, TagWriteExecutionContext context)
    {
        if (!context.EnabledTags.Contains(InvolvedPeopleTag) || !context.EffectiveTagSettings.InvolvedPeople)
        {
            return;
        }

        var values = ResolveOtherValues(context.SourceTrack, InvolvedPeopleTag, InvolvedPeopleRawTag);
        if (values.Count == 0)
        {
            return;
        }

        // Recognized roles are controlled exclusively by their own selections.
        // The legacy toggle may write unknown labels, never bypass a role's
        // Write/Overwrite decision through the combined representation.
        var unknown = SplitCombinedCreditTokens(values)
            .Where(entry => !SupportedTagCreditMappings.TryParseCombinedCreditEntry(entry, out _, out _))
            .ToList();
        if (unknown.Count == 0)
        {
            return;
        }

        var retainedRoles = SplitCombinedCreditTokens(
                ReadRawTagValues(tagWriteContext.File, tagWriteContext.Extension, InvolvedPeopleRawTag))
            .Where(entry => SupportedTagCreditMappings.TryParseCombinedCreditEntry(entry, out _, out _));
        var merged = retainedRoles.Concat(unknown).Distinct(StringComparer.Ordinal).ToList();
        SetRawIfAllowed(tagWriteContext, InvolvedPeopleTag, InvolvedPeopleRawTag, merged);
    }

    /// <summary>
    /// Shared credit-role write stage. Each canonical role resolves through
    /// SupportedTagCreditMappings and gets its own dedicated raw field, its own
    /// selection gate (whitelist key + effective settings flag) and its own
    /// overwrite gate (global overwrite or the role's own overwrite whitelist
    /// entry). A role present either in its dedicated field or as a recognized
    /// combined-credit entry ("Role: Name") counts as existing, so with
    /// overwrite disabled the stored value always wins and no conflicting
    /// duplicate is ever created. When a role write is granted, stale combined
    /// entries for exactly that role are superseded — every other combined
    /// entry (deselected roles, unrecognized labels) is retained.
    /// </summary>
    private static void WriteCreditRoleTags(TagWriteContext tagWriteContext, TagWriteExecutionContext context)
    {
        SupportedTagCreditMappings.NormalizeTrackCredits(context.SourceTrack);
        foreach (var role in SupportedTagCreditMappings.Definitions)
        {
            // Composer, lyricist, remixer and publisher keep their native
            // tag-library bindings (TCOM/TEXT/TXXX/TXXX) through their own
            // writers; a second dedicated field would duplicate the credit.
            if (role.Key is ComposerTag or LyricistTag or RemixerTag or "publisher")
            {
                continue;
            }

            WriteCreditRoleTag(tagWriteContext, context, role);
        }
    }

    private static void WriteCreditRoleTag(
        TagWriteContext tagWriteContext,
        TagWriteExecutionContext context,
        CreditRoleDefinition role)
    {
        if (!context.EnabledTags.Contains(role.Key) || !IsCreditRoleEnabled(context.EffectiveTagSettings, role.Key))
        {
            return;
        }

        SupportedTagCreditMappings.NormalizeTrackCredits(context.SourceTrack);
        var values = CollectCreditRoleValues(context.SourceTrack, role);
        if (values.Count == 0)
        {
            return;
        }

        var overwrite = context.Config.Overwrite
            || context.Config.OverwriteTags.Any(tag => string.Equals(tag?.Trim(), role.Key, StringComparison.OrdinalIgnoreCase));
        // The combined representation is stored separator-joined in some
        // containers (ID3 user text frames), so entries are split into tokens
        // before role resolution. Comma-joined payloads remain ambiguous with
        // names that contain commas and are treated as one token.
        var combinedTokens = SplitCombinedCreditTokens(
            ReadRawTagValues(tagWriteContext.File, tagWriteContext.Extension, InvolvedPeopleRawTag));
        var combinedForRole = combinedTokens
            .Where(entry => ResolvesToRole(entry, role.Key))
            .ToList();
        var rawName = role.Key switch
        {
            ComposerTag => ResolveComposerRawName(context.Extension),
            LyricistTag => ResolveLyricistRawName(context.Extension),
            RemixerTag when context.Extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase) => "TPE4",
            _ => role.RawTag
        };
        var hasDedicated = ReadRawTagValues(tagWriteContext.File, tagWriteContext.Extension, rawName).Count > 0;

        if (!overwrite && (hasDedicated || combinedForRole.Count > 0))
        {
            if (SupportedTagMap.TryGetValue(role.Key, out var retainedTag))
            {
                tagWriteContext.AttemptedTags.Add(retainedTag);
            }

            return;
        }

        if (combinedForRole.Count > 0)
        {
            var retained = combinedTokens
                .Where(entry => !ResolvesToRole(entry, role.Key))
                .ToList();
            if (retained.Count == 0)
            {
                RemoveRawTagValues(tagWriteContext, InvolvedPeopleRawTag);
            }
            else
            {
                WriteRawTagValues(tagWriteContext, InvolvedPeopleRawTag, retained);
            }
        }

        SetRaw(tagWriteContext, rawName, SupportedTagMap[role.Key], values);
    }

    private static bool ResolvesToRole(string entry, string roleKey)
    {
        return SupportedTagCreditMappings.TryParseCombinedCreditEntry(entry, out var key, out _)
            && string.Equals(key, roleKey, StringComparison.Ordinal);
    }

    /// <summary>
    /// ID3-family containers store the combined-credit field as one
    /// separator-joined string; Vorbis and MP4 dash boxes store one entry per
    /// value. Splitting on semicolons recovers entry granularity in both
    /// shapes; names containing semicolons are not representable in the joined
    /// shape.
    /// </summary>
    private static List<string> SplitCombinedCreditTokens(IEnumerable<string> storedValues)
    {
        var tokens = new List<string>();
        foreach (var stored in storedValues.Select(value => value.Trim()))
        {
            if (string.IsNullOrWhiteSpace(stored))
            {
                continue;
            }

            foreach (var piece in stored.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                tokens.AddRange(SplitJoinedEntryBoundaries(piece));
            }
        }

        return tokens;
    }

    /// <summary>
    /// A comma inside a combined-credit payload starts a new entry only when
    /// the following segment itself looks like a "Label: value" entry start;
    /// otherwise it continues the previous name (e.g. "Domingo, Plácido").
    /// </summary>
    private static List<string> SplitJoinedEntryBoundaries(string text)
    {
        var entries = new List<string>();
        var current = new StringBuilder();
        foreach (var segment in text.Split(','))
        {
            var candidate = segment.Trim();
            if (candidate.Length == 0)
            {
                current.Append(',');
                continue;
            }

            if (current.Length > 0 && LooksLikeEntryStart(candidate))
            {
                entries.Add(current.ToString().Trim());
                current.Clear();
            }
            else if (current.Length > 0)
            {
                current.Append(", ");
            }

            current.Append(candidate);
        }

        if (current.Length > 0)
        {
            entries.Add(current.ToString().Trim());
        }

        return entries;
    }

    private static bool LooksLikeEntryStart(string candidate)
    {
        var colonIndex = candidate.IndexOf(':');
        return colonIndex > 0
            && colonIndex < candidate.Length - 1
            && candidate[..colonIndex].Trim() is { Length: > 0 and <= 32 } label
            && !label.Contains(':');
    }

    /// <summary>
    /// Role values come from the provider-specific dedicated multi-value
    /// entries or, when a provider only supplies the legacy combined-credit
    /// representation, from recognized combined entries for this role.
    /// </summary>
    private static List<string> CollectCreditRoleValues(AutoTagTrack track, CreditRoleDefinition role)
    {
        var values = role.Key switch
        {
            LyricistTag => ResolveFirstClassOrOtherValues(track.Lyricist, track, LyricistTag, LyricistRawTag, "TEXT"),
            PublisherTag => ResolveFirstClassOrOtherValues(track.Publisher, track, PublisherTag, PublisherRawTag),
            RemixerTag => track.Remixers.Concat(ResolveOtherValues(track, role.Key, role.RawTag))
                .Distinct(StringComparer.Ordinal).ToList(),
            ComposerTag => ResolveOtherValues(track, ComposerTag, ComposerUpperTag, "TCOM"),
            _ => ResolveOtherValues(track, role.Key, role.RawTag)
        };
        if (values.Count > 0 || track.Other.Count == 0)
        {
            return values;
        }

        return CollectCombinedCreditRoleValues(track, role);
    }

    private static List<string> CollectCombinedCreditRoleValues(AutoTagTrack track, CreditRoleDefinition role)
    {
        var combined = new List<string>();
        foreach (var bucketKey in CombinedCreditBucketKeys)
        {
            if (!track.Other.TryGetValue(bucketKey, out var entries))
            {
                continue;
            }

            foreach (var entry in entries)
            {
                if (SupportedTagCreditMappings.TryParseCombinedCreditEntry(entry, out var key, out var name)
                    && string.Equals(key, role.Key, StringComparison.Ordinal)
                    && !string.IsNullOrWhiteSpace(name))
                {
                    combined.Add(name);
                }
            }
        }

        return combined.Distinct(StringComparer.Ordinal).ToList();
    }

    private static bool IsCreditRoleEnabled(TagSettings settings, string key)
    {
        return key switch
        {
            "songwriter" => settings.Songwriter,
            ComposerTag => settings.Composer,
            LyricistTag => settings.Lyricist,
            "producer" => settings.Producer,
            "executiveProducer" => settings.ExecutiveProducer,
            "coProducer" => settings.CoProducer,
            "additionalProducer" => settings.AdditionalProducer,
            "vocalProducer" => settings.VocalProducer,
            "engineer" => settings.Engineer,
            "recordingEngineer" => settings.RecordingEngineer,
            "mixingEngineer" => settings.MixingEngineer,
            "masteringEngineer" => settings.MasteringEngineer,
            "assistantEngineer" => settings.AssistantEngineer,
            "arranger" => settings.Arranger,
            "orchestrator" => settings.Orchestrator,
            "conductor" => settings.Conductor,
            "performer" => settings.Performer,
            RemixerTag => settings.Remixer,
            "djMixer" => settings.DjMixer,
            "publisher" => settings.Publisher,
            "director" => settings.Director,
            _ => false
        };
    }

    private static void WritePublisherTag(TagWriteContext tagWriteContext, TagWriteExecutionContext context)
    {
        if (SupportedTagCreditMappings.TryGetRole(PublisherTag, out var role))
            WriteCreditRoleTag(tagWriteContext, context, role);
    }

    private static void WriteDescriptionTag(TagWriteContext tagWriteContext, TagWriteExecutionContext context)
    {
        if (!context.EnabledTags.Contains(DescriptionTag) || !context.EffectiveTagSettings.Description)
        {
            return;
        }

        var values = ResolveFirstClassOrOtherValues(context.SourceTrack.Description, context.SourceTrack, DescriptionTag, DescriptionRawTag, CommentRawTag);
        if (values.Count == 0)
        {
            return;
        }

        var rawName = IsMp4Family(context.Extension) ? "ldes" : DescriptionRawTag;
        SetRawIfAllowed(tagWriteContext, DescriptionTag, rawName, values);
    }

    private static void WriteSourceTag(TagWriteContext tagWriteContext, TagWriteExecutionContext context)
    {
        if (!context.EnabledTags.Contains(SourceTag) || !context.EffectiveTagSettings.Source)
        {
            return;
        }

        if (string.Equals(context.PlatformId, ShazamPlatform, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var sourceValues = ResolveOtherValues(context.SourceTrack, SourceTag);
        if (sourceValues.Count == 0)
        {
            sourceValues.Add(context.PlatformId.ToUpperInvariant());
        }

        SetRawIfAllowed(tagWriteContext, SourceTag, SourceRawTag, sourceValues);

        var sourceIdValues = ResolveOtherValues(context.SourceTrack, "sourceId", "SOURCE_ID", SourceIdRawTag);
        if (sourceIdValues.Count == 0 && !string.IsNullOrWhiteSpace(context.SourceTrack.TrackId))
        {
            sourceIdValues.Add(context.SourceTrack.TrackId);
        }
        if (sourceIdValues.Count > 0)
        {
            SetRawIfAllowed(tagWriteContext, SourceTag, SourceIdRawTag, sourceIdValues);
        }
    }

    private static void WriteRatingTag(TagWriteContext tagWriteContext, TagWriteExecutionContext context)
    {
        if (!context.EnabledTags.Contains(RatingTag) || !context.EffectiveTagSettings.Rating)
        {
            return;
        }

        var values = ResolveOtherValues(context.SourceTrack, RatingTag, RatingRawTag);
        if (values.Count == 0)
        {
            return;
        }

        SetRawIfAllowed(tagWriteContext, RatingTag, RatingRawTag, values);
    }

    private static void WriteLanguageTag(TagWriteContext tagWriteContext, TagWriteExecutionContext context)
    {
        if (!context.EnabledTags.Contains(LanguageTag))
        {
            return;
        }

        var values = GetTrackLanguageValues(context.SourceTrack);

        if (values.Count == 0)
        {
            return;
        }

        SetRawIfAllowed(tagWriteContext, LanguageTag, LanguageRawTag, values);
    }

    private static void WriteArtistMetadataTags(TagWriteContext tagWriteContext, TagWriteExecutionContext context)
    {
        foreach (var field in DeezSpoTag.Core.Models.ArtistEnrichmentFields.RawNames
                     .Where(candidate => candidate.Key != LanguageTag && context.EnabledTags.Contains(candidate.Key)))
        {
            var values = GetArtistFieldValues(context.SourceTrack, field.Key);
            if (values.Count > 0) SetRawIfAllowed(tagWriteContext, field.Key, field.Value, values);
        }
    }


    private static void WriteExplicitTag(TagWriteContext tagWriteContext, TagWriteExecutionContext context)
    {
        if (!context.EnabledTags.Contains(ExplicitTag) || !context.SourceTrack.Explicit.HasValue)
        {
            return;
        }

        SetRaw(
            tagWriteContext,
            ItunesAdvisoryTag,
            SupportedTag.Explicit,
            new List<string> { context.SourceTrack.Explicit.Value ? "1" : "0" });
    }

    private static void WriteOtherTags(TagWriteContext tagWriteContext, TagWriteExecutionContext context)
    {
        if (!context.EnabledTags.Contains(OtherTagsTag)
            && !context.EnabledTags.Contains(ReleaseTypeTag))
        {
            return;
        }

        RemoveRequestedRawTags(tagWriteContext, context);
        if (context.SourceTrack.Other.Count == 0)
        {
            return;
        }

        foreach (var kvp in context.SourceTrack.Other)
        {
            if (!TryResolveOtherTagWrite(context, kvp.Key, out var supportedTag))
            {
                continue;
            }

            SetRaw(tagWriteContext, kvp.Key, supportedTag, kvp.Value.ToList());
        }
    }

    private static void RemoveRequestedRawTags(TagWriteContext tagWriteContext, TagWriteExecutionContext context)
    {
        if (!context.EnabledTags.Contains(OtherTagsTag))
        {
            return;
        }

        foreach (var rawName in context.SourceTrack.RawTagsToRemove)
        {
            RemoveRawTagValues(tagWriteContext, rawName);
        }
    }

    private static bool TryResolveOtherTagWrite(
        TagWriteExecutionContext context,
        string rawName,
        out SupportedTag supportedTag)
    {
        supportedTag = SupportedTag.OtherTags;
        if (IsNonPersistedOtherRawKey(rawName))
        {
            return false;
        }

        var isReleaseType = rawName.Equals(ReleaseTypeRawTag, StringComparison.OrdinalIgnoreCase);
        if (isReleaseType ? !HasReleaseTypeTagEnabled(context.EnabledTags) : !context.EnabledTags.Contains(OtherTagsTag))
        {
            return false;
        }

        if (!ShouldAllowLyricsOtherTagKey(
                rawName,
                context.AllowsLyricsBySettings,
                context.AllowsSyncedType,
                context.AllowsUnsyncedType,
                context.AllowsTtmlByFormat,
                !context.ShouldSkipEmbeddedLyrics))
        {
            return false;
        }

        supportedTag = isReleaseType ? SupportedTag.ReleaseType : SupportedTag.OtherTags;
        return true;
    }

    private static void WriteMetaTag(TagWriteContext tagWriteContext, TagWriteExecutionContext context)
    {
        if (!context.EnabledTags.Contains(MetaTagsTag))
        {
            return;
        }

        SetRaw(tagWriteContext, TaggedDateTag, SupportedTag.MetaTags, new List<string> { $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}_AT" });
    }

    private static string ResolveTemplateMaterializationDestination(
        string sourcePath,
        string destinationPath,
        DeezSpoTagSettings settings)
    {
        if (!IOFile.Exists(destinationPath) || ShouldOverwriteMaterializedFile(settings))
        {
            return destinationPath;
        }

        var directory = Path.GetDirectoryName(destinationPath) ?? "";
        var filename = Path.GetFileNameWithoutExtension(destinationPath);
        var extension = Path.GetExtension(destinationPath);
        for (var index = 1; index < 10_000; index++)
        {
            var candidate = Path.Join(directory, $"{filename} ({index}){extension}");
            if (!IOFile.Exists(candidate) && !PathsReferToSameFile(sourcePath, candidate))
            {
                return candidate;
            }
        }

        throw new IOException($"Could not allocate a unique manual enrichment destination for {destinationPath}.");
    }

    internal static string ResolveStylesTagName(AutoTagRunnerConfig config, string extension)
    {
        if (config.StylesCustomTag == null)
        {
            return StyleUpperTag;
        }

        if (extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase))
        {
            return string.IsNullOrWhiteSpace(config.StylesCustomTag.Id3) ? StyleUpperTag : config.StylesCustomTag.Id3;
        }

        if (extension.Equals(FlacExtension, StringComparison.OrdinalIgnoreCase))
        {
            return string.IsNullOrWhiteSpace(config.StylesCustomTag.Vorbis) ? StyleUpperTag : config.StylesCustomTag.Vorbis;
        }

        if (IsMp4Family(extension))
        {
            return string.IsNullOrWhiteSpace(config.StylesCustomTag.Mp4) ? StyleUpperTag : config.StylesCustomTag.Mp4;
        }

        return StyleUpperTag;
    }

    /// <summary>The physical Mood field for this container: the configured
    /// custom tag only while the Mood custom-tag handling option is selected,
    /// otherwise the standard TMOO/MOOD field. Eligibility probes, overwrite
    /// guards, writers and read-back all resolve through this one helper.</summary>
    internal static string ResolveMoodTagName(AutoTagRunnerConfig config, string extension)
    {
        var standard = extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase) ? "TMOO" : "MOOD";
        if (!string.Equals(config.StylesOptions, "moodCustomTag", StringComparison.OrdinalIgnoreCase)
            || config.MoodCustomTag == null)
        {
            return standard;
        }

        if (extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase))
        {
            return string.IsNullOrWhiteSpace(config.MoodCustomTag.Id3) ? standard : config.MoodCustomTag.Id3;
        }

        if (extension.Equals(FlacExtension, StringComparison.OrdinalIgnoreCase))
        {
            return string.IsNullOrWhiteSpace(config.MoodCustomTag.Vorbis) ? standard : config.MoodCustomTag.Vorbis;
        }

        if (IsMp4Family(extension))
        {
            return string.IsNullOrWhiteSpace(config.MoodCustomTag.Mp4) ? standard : config.MoodCustomTag.Mp4;
        }

        return standard;
    }

    private static string ResolveSeparatorForFormat(AutoTagRunnerConfig config, string extension)
    {
        if (extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase))
        {
            return config.Separators?.Id3 ?? ", ";
        }

        if (extension.Equals(FlacExtension, StringComparison.OrdinalIgnoreCase))
        {
            return config.Separators?.Vorbis ?? "";
        }

        if (IsMp4Family(extension))
        {
            return config.Separators?.Mp4 ?? ", ";
        }

        return ", ";
    }

    private static string FormatAudioFeature(double value)
    {
        return value.ToString("0.###", CultureInfo.InvariantCulture);
    }

    private static string ResolveFormatName(string extension)
    {
        if (extension.Equals(FlacExtension, StringComparison.OrdinalIgnoreCase)) return VorbisFormat;
        if (extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase)) return "id3";
        return "mp4";
    }

    private static void WriteDate(DateWriteContext context)
    {
        var (file, extension, kind, date, tag, config, useNullSeparator) = context;
        var forceOverwrite = context.ForceOverwrite;
        var useYearOnly = IsYearOnlyDateFormat(config.Technical?.DateFormat);
        var payload = new DateWritePayload(
            Date: date,
            UseYearOnly: useYearOnly,
            Year: date.Year.ToString(CultureInfo.InvariantCulture),
            DateString: useYearOnly
                ? date.Year.ToString(CultureInfo.InvariantCulture)
                : date.ToString(IsoDateFormat, CultureInfo.InvariantCulture));

        if (extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase))
        {
            WriteId3Date(file, kind, tag, config, payload, useNullSeparator, forceOverwrite);
            return;
        }

        if (extension.Equals(FlacExtension, StringComparison.OrdinalIgnoreCase))
        {
            WriteVorbisDate(file, kind, tag, config, payload.DateString, forceOverwrite);
            return;
        }

        WriteMp4Date(file, extension, kind, tag, config, payload.DateString, forceOverwrite);
    }

    private static void WriteId3Date(
        TagLib.File file,
        string kind,
        SupportedTag tag,
        AutoTagRunnerConfig config,
        DateWritePayload payload,
        bool useNullSeparator,
        bool forceOverwrite)
    {
        var id3 = (TagLib.Id3v2.Tag)file.GetTag(TagTypes.Id3v2, true);
        if (kind == ReleaseDateTag)
        {
            if (!forceOverwrite && ShouldSkipId3ReleaseDate(config, tag, id3, payload.UseYearOnly))
            {
                return;
            }

            // Write the whole value to TDRC for both ID3 versions. TagLib maps the
            // legacy TYER/TDAT pair onto a composite TDRC frame: writing them as
            // separate fields first swapped month/day and then froze the composite
            // so a later overwrite could not update it. The tag version itself is
            // still selected by PrepareId3Version.
            SetId3Raw(id3, "TDRC", new List<string> { payload.DateString }, ", ", useNullSeparator);
            return;
        }

        if (!ShouldOverwriteTag(config, tag) && TagRawProbe.HasId3Raw(id3, "TDRL"))
        {
            return;
        }

        SetId3Raw(id3, "TDRL", new List<string> { payload.DateString }, ", ", useNullSeparator);
    }

    private static void WriteVorbisDate(
        TagLib.File file,
        string kind,
        SupportedTag tag,
        AutoTagRunnerConfig config,
        string dateString,
        bool forceOverwrite)
    {
        var vorbis = (TagLib.Ogg.XiphComment)file.GetTag(TagTypes.Xiph, true);
        var field = kind == ReleaseDateTag ? "DATE" : OriginalDateUpperTag;
        if (!forceOverwrite && !ShouldOverwriteTag(config, tag) && TagRawProbe.HasVorbisRaw(vorbis, field))
        {
            return;
        }

        SetVorbisRaw(vorbis, field, new List<string> { dateString }, "");
    }

    private static void WriteMp4Date(
        TagLib.File file,
        string extension,
        string kind,
        SupportedTag tag,
        AutoTagRunnerConfig config,
        string dateString,
        bool forceOverwrite)
    {
        if (!IsMp4Family(extension))
        {
            return;
        }

        if (kind == ReleaseDateTag)
        {
            if (!forceOverwrite && !ShouldOverwriteTag(config, tag)
                && (Mp4TagHelper.HasRaw(file, "©day")
                    || Mp4TagHelper.HasRaw(file, "DATE")))
            {
                return;
            }

            Mp4TagHelper.SetDate(file, dateString);
            var appleRelease = (TagLib.Mpeg4.AppleTag)file.GetTag(TagTypes.Apple, true);
            TrySetAppleDashBox(appleRelease, "DATE", new[] { dateString });
            return;
        }

        if (kind != PublishDateTag)
        {
            return;
        }

        if (!ShouldOverwriteTag(config, tag) && Mp4TagHelper.HasRaw(file, OriginalDateUpperTag))
        {
            return;
        }

        var apple = (TagLib.Mpeg4.AppleTag)file.GetTag(TagTypes.Apple, true);
        TrySetAppleDashBox(apple, "ORIGINALDATE", new[] { dateString });
    }

    private static void WriteId3TrackNumber(
        TagLib.File file,
        string numberText,
        int? total,
        SupportedTag tag,
        AutoTagRunnerConfig config,
        bool useNullSeparator,
        bool isDisc)
    {
        var id3 = (TagLib.Id3v2.Tag)file.GetTag(TagTypes.Id3v2, true);
        if (!ShouldOverwriteTag(config, tag) && (isDisc ? id3.Disc > 0 : id3.Track > 0))
        {
            return;
        }

        var value = total.HasValue ? $"{numberText}/{total.Value}" : numberText;
        var frame = TagLib.Id3v2.TextInformationFrame.Get(id3, isDisc ? "TPOS" : "TRCK", true);
        if (useNullSeparator)
        {
            frame.TextEncoding = TagLib.StringType.UTF16;
        }
        frame.Text = new[] { value };
    }

    private static void WriteVorbisTrackNumber(
        TagLib.File file,
        string numberText,
        int? total,
        SupportedTag tag,
        AutoTagRunnerConfig config,
        bool isDisc)
    {
        var vorbis = (TagLib.Ogg.XiphComment)file.GetTag(TagTypes.Xiph, true);
        var field = isDisc ? "DISCNUMBER" : TrackNumberUpperTag;
        if (!ShouldOverwriteTag(config, tag) && TagRawProbe.HasVorbisRaw(vorbis, field))
        {
            return;
        }

        SetVorbisRaw(vorbis, field, new List<string> { numberText }, "");
        if (isDisc
            && total.HasValue
            && (ShouldOverwriteTag(config, SupportedTag.DiscTotal) || !TagRawProbe.HasVorbisRaw(vorbis, DiscTotalRawTag)))
        {
            SetVorbisRaw(vorbis, DiscTotalRawTag, new List<string> { total.Value.ToString(CultureInfo.InvariantCulture) }, "");
        }
        if (!isDisc
            && total.HasValue
            && (ShouldOverwriteTag(config, SupportedTag.TrackTotal) || !TagRawProbe.HasVorbisRaw(vorbis, TrackTotalRawTag)))
        {
            SetVorbisRaw(vorbis, TrackTotalRawTag, new List<string> { total.Value.ToString(CultureInfo.InvariantCulture) }, "");
        }
    }

    private static void WriteMp4TrackNumber(
        TagLib.File file,
        int number,
        int? total,
        SupportedTag tag,
        AutoTagRunnerConfig config,
        bool isDisc,
        string extension)
    {
        if (!IsMp4Family(extension))
        {
            return;
        }

        if (!ShouldOverwriteTag(config, tag) && (isDisc ? file.Tag.Disc > 0 : file.Tag.Track > 0))
        {
            return;
        }

        if (!isDisc)
        {
            file.Tag.Track = (uint)number;
            if (total.HasValue
                && (ShouldOverwriteTag(config, SupportedTag.TrackTotal) || file.Tag.TrackCount == 0))
            {
                file.Tag.TrackCount = (uint)total.Value;
            }
            return;
        }

        file.Tag.Disc = (uint)number;
        if (total.HasValue)
        {
            file.Tag.DiscCount = (uint)total.Value;
        }
    }

    private static readonly Dictionary<string, string> GenreAcronymSpellings =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ccm"] = "CCM", ["edm"] = "EDM", ["ebm"] = "EBM", ["aor"] = "AOR",
            ["uk"] = "UK", ["us"] = "US", ["usa"] = "USA", ["dnb"] = "DnB",
            ["idm"] = "IDM", ["r&b"] = "R&B"
        };

    internal static string CapitalizeGenre(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return input;
        }

        var words = input.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < words.Length; i++)
        {
            var chars = words[i].ToCharArray();
            if (chars.Length == 0)
            {
                continue;
            }

            // Capitalize word starts without flattening the remaining casing:
            // R&B, HipHop and EDM must survive capitalization untouched.
            chars[0] = char.ToUpperInvariant(chars[0]);
            for (var c = 1; c < chars.Length; c++)
            {
                // Both '&' and '-' start a new part of a compound, so both hand over a
                // capital. R&B stays R&B, and K-Pop and Hip-Hop survive instead of
                // decaying into K-pop and Hip-hop on every pass. Capitalising after a
                // hyphen is also what keeps an established spelling such as
                // "Coupé-Décalé" intact, which is the difference between a readable
                // tag and a visibly wrong one.
                // A digit-led compound is the exception: "16-bit" and "2-step" are
                // single lexical units rather than a title split across a hyphen, so
                // they keep the spelling the vocabulary already uses.
                if ((chars[c - 1] == '&'
                     || (chars[c - 1] == '-' && char.IsLetter(chars[c - 2])))
                    && char.IsLetter(chars[c]))
                {
                    chars[c] = char.ToUpperInvariant(chars[c]);
                }
            }

            var word = new string(chars);
            words[i] = GenreAcronymSpellings.TryGetValue(word, out var spelling) ? spelling : word;
        }

        return string.Join(' ', words);
    }

    private static bool IsGenreOrStyleRawTag(string rawName)
        => GenreTagFieldNames.IsGenreOrStyle(rawName)
           || GenreTagFieldNames.IsGenreOrStyle(Mp4RawTagNameNormalizer.Normalize(rawName));

    private static bool IsGenreRawTag(string rawName)
    {
        var normalized = rawName.Trim();
        var mp4Normalized = Mp4RawTagNameNormalizer.Normalize(normalized);
        return normalized.Equals("TCON", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals(Mp4GenreTag, StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("©gen", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals($"----:com.apple.iTunes:{Mp4GenreTag}", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals($"iTunes:{Mp4GenreTag}", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals($"com.apple.iTunes:{Mp4GenreTag}", StringComparison.OrdinalIgnoreCase)
            || mp4Normalized.Equals(Mp4GenreTag, StringComparison.OrdinalIgnoreCase)
            || mp4Normalized.Equals("©gen", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Keeps the file's existing genre order when the sanitized values are the same
    /// set (case-insensitive) as the tags already on the file. Platform payloads
    /// reorder genres between runs, and with genre in overwriteTags every run rewrote
    /// them in that platform's order — producing order-only diffs (HipHop, Rap →
    /// Rap, HipHop) with no content change. The returned list keeps the file's order
    /// while adopting the sanitized values' casing; any real set change keeps the
    /// platform order.
    /// </summary>
    internal static List<string> PreserveGenreOrderWhenSetEqual(List<string> values, IEnumerable<string?>? existingGenres)
    {
        if (values.Count == 0 || existingGenres == null)
        {
            return values;
        }

        var existingList = existingGenres
            .Select(value => value?.Trim() ?? string.Empty)
            .Where(value => value.Length > 0)
            .ToList();
        if (existingList.Count != values.Count)
        {
            return values;
        }

        var sanitizedByNormalized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in values)
        {
            var key = value?.Trim() ?? string.Empty;
            if (key.Length == 0 || !sanitizedByNormalized.TryAdd(key, value ?? string.Empty))
            {
                return values;
            }
        }

        var ordered = new List<string>(values.Count);
        foreach (var existing in existingList)
        {
            if (!sanitizedByNormalized.TryGetValue(existing, out var sanitized))
            {
                return values;
            }

            ordered.Add(sanitized);
        }

        return ordered;
    }

    private static string ResolveAtlAdditionalValue(Dictionary<string, string> additional, string key)
    {
        return additional.TryGetValue(key, out var value)
            ? value
            : string.Empty;
    }

    private static List<string> ResolveOtherValues(AutoTagTrack track, params string[] keys)
    {
        var values = new List<string>();
        foreach (var key in keys)
        {
            if (string.IsNullOrWhiteSpace(key) || !track.Other.TryGetValue(key, out var keyValues))
            {
                continue;
            }

            values = values
                .Concat(keyValues.SelectMany(SplitCompositeRawValues))
                .Where(static value => !string.IsNullOrWhiteSpace(value))
                .Select(static value => value.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        return values;
    }

    private static List<string> ResolveFirstClassOrOtherValues(string? firstClassValue, AutoTagTrack track, params string[] keys)
    {
        var values = ResolveOtherValues(track, keys);
        if (!string.IsNullOrWhiteSpace(firstClassValue))
        {
            values.Insert(0, firstClassValue.Trim());
        }

        return values
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Select(static value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static int? ResolveFirstPositiveInt(AutoTagTrack track, params string[] keys)
    {
        return ResolveOtherValues(track, keys)
            .Select(raw => int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : (int?)null)
            .FirstOrDefault(parsed => parsed > 0);
    }

    private static string ResolveComposerRawName(string extension)
    {
        if (extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase))
        {
            return "TCOM";
        }

        if (extension.Equals(FlacExtension, StringComparison.OrdinalIgnoreCase))
        {
            return ComposerUpperTag;
        }

        return "©wrt";
    }

    private static string ResolveArtistSeparator(AutoTagRunnerConfig config, string filePath)
    {
        if (config.Separators == null)
        {
            return "";
        }

        var extension = Path.GetExtension(filePath);
        if (extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase))
        {
            return config.Separators.Id3 ?? "";
        }

        if (IsMp4Family(extension))
        {
            return config.Separators.Mp4 ?? "";
        }

        return config.Separators.Vorbis ?? "";
    }
}
