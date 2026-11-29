namespace DeezSpoTag.Web.Services.AutoTag;

public sealed class BoomplayPlatform : AutoTagPlatformBase
{
    public BoomplayPlatform(IWebHostEnvironment environment) : base(environment) { }

    public override AutoTagPlatformDescriptor Describe()
        => CreateDescriptor(new PlatformInfo
        {
            Id = "boomplay",
            Name = "Boomplay",
            Description = "Metadata from Boomplay tracks",
            Version = "1.0.0",
            MaxThreads = 1,
            RequiresAuth = false,
            DownloadTags = CreateDownloadTags(
                "title", "artist", "albumArtist", "album", "trackNumber", "discNumber", "genre",
                "date", "isrc", "length", "cover", "label", "bpm", "key", "mood", "activity",
                "composer", "publisher", "language", "source", "url", "trackId", "recordingId",
                "releaseId", "albumId"),
            SupportedTags = CreateSupportedTags(
                SupportedTag.Title, SupportedTag.Artist, SupportedTag.AlbumArtist, SupportedTag.Album,
                SupportedTag.AlbumArt, SupportedTag.URL, SupportedTag.TrackId, SupportedTag.RecordingId,
                SupportedTag.ReleaseId, SupportedTag.AlbumId, SupportedTag.Duration, SupportedTag.TrackNumber,
                SupportedTag.DiscNumber, SupportedTag.ISRC, SupportedTag.ReleaseDate, SupportedTag.Genre,
                SupportedTag.Mood, SupportedTag.Activity, SupportedTag.Label, SupportedTag.BPM,
                SupportedTag.Key, SupportedTag.Composer, SupportedTag.Publisher, SupportedTag.Language,
                SupportedTag.Source),
            CustomOptions = CreateOptions(
                MatchByIdOption("Boomplay"), SearchLimitOption(),
                NumberOption("min_strictness", "Minimum matching strictness (%)", new(0, 100, 1, 92, Slider: true),
                    "Floor for the artist/title identity gate, expressed as a percentage. Combined with the global strictness setting; defaults to 92%."))
        }, "boomplay.png");
}
