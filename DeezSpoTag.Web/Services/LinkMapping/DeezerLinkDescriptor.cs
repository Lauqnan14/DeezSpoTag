namespace DeezSpoTag.Web.Services.LinkMapping;

public sealed record DeezerLinkDescriptor(
    string Type,
    string Id,
    string Url,
    string? DeezerAlbumId = null);
