namespace DeezSpoTag.Web.Services.AutoTag;

public sealed class AudiomackPlatform : AutoTagPlatformBase
{
    public AudiomackPlatform(IWebHostEnvironment environment) : base(environment) { }

    public override AutoTagPlatformDescriptor Describe()
        => CreateDescriptor(new PlatformInfo
        {
            Id = "audiomack",
            Name = "Audiomack",
            Description = "Metadata from Audiomack songs; strong African and urban catalog coverage. Anonymous access, no account needed.",
            Version = "1.0.0",
            MaxThreads = 1,
            RequiresAuth = false,
            DownloadTags = CreateDownloadTags(
                "title", "artist", "albumArtist", "album", "cover", "url", "source", "trackId",
                "artistId", "albumId", "isrc", "barcode", "explicit", "length", "date", "genre",
                "style", "mood", "label"),
            SupportedTags = CreateSupportedTags(
                SupportedTag.Title, SupportedTag.Artist, SupportedTag.AlbumArtist, SupportedTag.Album,
                SupportedTag.AlbumArt, SupportedTag.URL, SupportedTag.Source, SupportedTag.TrackId,
                SupportedTag.ArtistId, SupportedTag.AlbumId, SupportedTag.ISRC, SupportedTag.Barcode,
                SupportedTag.Explicit, SupportedTag.Duration, SupportedTag.ReleaseDate, SupportedTag.Genre,
                SupportedTag.Style, SupportedTag.Mood, SupportedTag.Label),
            CustomOptions = CreateOptions(MatchByIdOption("Audiomack"), SearchLimitOption())
        }, "audiomack.png");
}
