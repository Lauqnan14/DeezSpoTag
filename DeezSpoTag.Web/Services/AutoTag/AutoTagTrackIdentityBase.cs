using DeezSpoTag.Core.Models;

namespace DeezSpoTag.Web.Services.AutoTag;

public abstract class AutoTagTrackIdentityBase : AudioFeaturesBase
{
    public string Title { get; set; } = "";
    public List<string> Artists { get; set; } = new();
    public List<string> AlbumArtists { get; set; } = new();
    public string? Album { get; set; }
    public string? TrackId { get; set; }
    public string? RecordingId { get; set; }
    public string? ArtistId { get; set; }
    public List<string> ArtistIds { get; set; } = new();
    public string? AlbumArtistId { get; set; }
    public List<string> AlbumArtistIds { get; set; } = new();
    public string? MediumTrackId { get; set; }
    public string? ReleaseGroupId { get; set; }
    public string? AlbumId { get; set; }
    public string? ReleaseStatus { get; set; }
    public string? ReleaseCountry { get; set; }
    public string? Barcode { get; set; }
    public List<string> Media { get; set; } = new();
    public int? TrackNumber { get; set; }
    public int? TrackTotal { get; set; }
    public string? ReleaseType { get; set; }
    public int? DiscNumber { get; set; }
    public int? DiscTotal { get; set; }
    public string? Isrc { get; set; }
    public List<string> Isrcs { get; set; } = new();
    public string? Label { get; set; }
    public List<string> Labels { get; set; } = new();
    public string? CatalogNumber { get; set; }
    public List<string> CatalogNumbers { get; set; } = new();
    public string? Lyricist { get; set; }
    public List<string> Genres { get; set; } = new();
    public string? Art { get; set; }
    public List<string> Remixers { get; set; } = new();
    public DateTime? ReleaseDate { get; set; }
}
