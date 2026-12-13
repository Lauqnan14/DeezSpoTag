namespace DeezSpoTag.Web.Services.DiscoverySpotlight;

/// <summary>
/// Discovery Spotlight candidate categories. The Phase-1 set is backed by
/// existing DeezSpoTag services; categories without a real generator are
/// intentionally absent rather than fabricated.
/// </summary>
public static class DiscoverySpotlightCategories
{
    public const string Soundtrack = "soundtrack";
    public const string Release = "release";
    public const string Watchlist = "watchlist";
    public const string Catalogue = "catalogue";
    public const string Rediscovery = "rediscovery";
    public const string Genre = "genre";
    public const string Style = "style";
    public const string Mood = "mood";
    public const string Trending = "trending";
    public const string Personalized = "personalized";
    public const string Regional = "regional";
    public const string Recommendation = "recommendation";

    public static readonly IReadOnlyList<string> PhaseOne = new[]
    {
        Soundtrack, Release, Watchlist, Catalogue, Rediscovery,
        Genre, Style, Mood, Trending, Personalized, Regional, Recommendation
    };

    public static readonly IReadOnlyDictionary<string, string> Labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [Soundtrack] = "Soundtracks from enabled libraries",
        [Release] = "New music by library artists",
        [Watchlist] = "Watchlist",
        [Catalogue] = "Discography discoveries",
        [Rediscovery] = "Library rediscovery",
        [Genre] = "Genre spotlight",
        [Style] = "Style spotlight",
        [Mood] = "Mood discovery",
        [Trending] = "Trending music",
        [Personalized] = "Personalized playlists",
        [Regional] = "Regional discovery",
        [Recommendation] = "Recommendations"
    };
}

/// <summary>One real workflow action for a discovery (existing app routes only).</summary>
public sealed class DiscoveryAction
{
    public string Label { get; set; } = string.Empty;

    public string Href { get; set; } = string.Empty;

    public bool External { get; set; }

    /// <summary>
    /// Optional in-app YouTube playback target (video id). When present the
    /// client renders its inline player instead of navigating to Href.
    /// </summary>
    public string? YoutubeId { get; set; }
    public string? TrackTitle { get; set; }
    public string? TrackArtist { get; set; }
    public string? CoverUrl { get; set; }
}

/// <summary>
/// A normalized Discovery Spotlight candidate. Artwork-derived colors are
/// computed client-side from the artwork pixels; the server never assigns
/// predetermined colors.
/// </summary>
public sealed class DiscoveryCandidate
{
    public string Id { get; set; } = string.Empty;

    /// <summary>Stable cross-provider identity used for dedupe/history.</summary>
    public string CanonicalKey { get; set; } = string.Empty;

    public string Category { get; set; } = string.Empty;

    /// <summary>"standard" | "cinema" | "collage".</summary>
    public string Layout { get; set; } = "standard";

    public string Eyebrow { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string Subtitle { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public string? ArtworkUrl { get; set; }

    public string? BackdropUrl { get; set; }

    public List<string> CollageUrls { get; set; } = new();

    public string SourceLabel { get; set; } = string.Empty;

    public string Provider { get; set; } = string.Empty;

    /// <summary>
    /// The section this candidate came from (a home-feed section, an artist,
    /// a soundtrack library, a recommendation station...). Selection keeps
    /// at most one candidate per section so one section cannot dominate.
    /// </summary>
    public string SourceSection { get; set; } = string.Empty;

    /// <summary>Soundtrack candidates only: "{serverType}:{libraryId}" for eligibility re-filtering.</summary>
    public string? LibraryKey { get; set; }

    public double Score { get; set; }

    public DateTimeOffset? RecencyUtc { get; set; }

    public List<DiscoveryAction> Actions { get; set; } = new();
}

public sealed class DiscoverySpotlightResponse
{
    public bool Enabled { get; set; } = true;

    public bool Stale { get; set; }

    public DateTimeOffset GeneratedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// Stable identity of this held set. Watch history is scoped to it, so
    /// a rollover starts a fresh history window on the server.
    /// </summary>
    public string GenerationId { get; set; } = string.Empty;

    /// <summary>When this generation expires and a replacement becomes due.</summary>
    public DateTimeOffset? ExpiresAtUtc { get; set; }

    /// <summary>
    /// When clients should check again. Equals ExpiresAtUtc normally; during
    /// quiet hours it is the next 06:00 local, when refresh resumes.
    /// </summary>
    public DateTimeOffset? NextCheckAtUtc { get; set; }

    public List<DiscoveryCandidate> Candidates { get; set; } = new();
}
