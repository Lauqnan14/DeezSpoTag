using DeezSpoTag.Core.Models;

namespace DeezSpoTag.Web.Services.AutoTag;

public sealed class AutoTagAudioInfo
{
    public string Title { get; set; } = "";
    public string Artist { get; set; } = "";
    public List<string> Artists { get; set; } = new();
    public string? Album { get; set; }
    public int? DurationSeconds { get; set; }
    public string? Isrc { get; set; }
    public int? TrackNumber { get; set; }

    /// <summary>Path of the file being tagged. Read by the Lyrics and Artwork partials, so it must
    /// stay on this type for the AutoTag runner to compile.</summary>
    public string? FilePath { get; set; }
    public Dictionary<string, List<string>> Tags { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool HasEmbeddedTitle { get; set; }
    public bool HasEmbeddedArtist { get; set; }
}

public sealed class AutoTagMatchingConfig
{
    public bool MatchDuration { get; set; }
    public int MaxDurationDifferenceSeconds { get; set; } = 30;
    public double Strictness { get; set; } = 0.7;
    public MultipleMatchesSort MultipleMatches { get; set; } = MultipleMatchesSort.Default;
    public string? PreferredReleaseType { get; set; }
    // External-file enrichment chooses among real releases; ordinary matching stays strict.
    public bool PreferAvailableRelease { get; set; }
}

public sealed class AutoTagMatchResult
{
    public double Accuracy { get; set; }
    public AutoTagTrack Track { get; set; } = new();
    public string? MatchStrategy { get; set; }

    /// <summary>Immutable provider-native identity snapshot captured immediately after
    /// the matcher returned, before any later pipeline step mutates <see cref="Track"/>.
    /// Null means the caller did not capture identity for this match.</summary>
    internal ProviderIdentityPayload? ProviderIdentity { get; set; }
}

public sealed class AutoTagTrack : AutoTagTrackIdentityBase
{
    public string? Url { get; set; }
    public string? ReleaseId { get; set; }
    public TimeSpan? Duration { get; set; }
    public string? Publisher { get; set; }
    public string? Description { get; set; }
    public List<string> Styles { get; set; } = new();
    public long? Bpm { get; set; }
    public string? Key { get; set; }
    public string? Version { get; set; }
    public string? Mood { get; set; }

    /// <summary>
    /// The provider's mood labels, one entry per label, in provider order.
    /// The flattened <see cref="Mood"/> string is display text; matching a mood
    /// against other fields must use these whole labels, because a label may
    /// itself contain a separator character.
    /// </summary>
    public IReadOnlyList<string> MoodValues { get; set; } = [];
    public string? Activity { get; set; }
    public bool? Explicit { get; set; }
    public DateTime? PublishDate { get; set; }
    public Dictionary<string, List<string>> Other { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> RawTagsToRemove { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Resolved, provider-independent artist location/language metadata.
    /// Populated by the shared enrichment pipeline regardless of file-write selection.</summary>
    public DeezSpoTag.Core.Models.ArtistEnrichmentMetadata? ArtistMetadata { get; set; }

    public bool ArtistMetadataUsesSingleArtistPreference { get; set; }

    public IReadOnlyList<DeezSpoTag.Core.Models.ArtistEnrichmentMetadata> ArtistMetadataRecords { get; set; } = [];

    /// <summary>Language evidence qualified against the matched recording.</summary>
    public IReadOnlyList<DeezSpoTag.Core.Models.LanguageMetadataEvidence>? TrackLanguageEvidence { get; set; }
}
