using System.Text.Json;

namespace DeezSpoTag.Web.Services.Audiomack;

/// <summary>
/// A playlist as returned by Audiomack chart/browse payloads. The playlist
/// object's <c>artist</c> is a full artist object (not a plain name), so the
/// owner name/slug are lifted into flat fields for UI consumption.
/// </summary>
public sealed record AudiomackPlaylistCandidate(
    string? Id,
    string? Title,
    string? ArtistName,
    string? ArtistSlug,
    string? UrlSlug,
    string? Genre,
    string? Image,
    int? TrackCount,
    string? Url)
{
    /// <summary>Canonical audiomack.com playlist URL when one can be built or was supplied.</summary>
    public string? CanonicalUrl => !string.IsNullOrWhiteSpace(Url)
        ? Url
        : !string.IsNullOrWhiteSpace(ArtistSlug) && !string.IsNullOrWhiteSpace(UrlSlug)
            ? $"https://audiomack.com/{ArtistSlug}/playlist/{UrlSlug}"
            : null;

    /// <summary>
    /// Parses a playlist object defensively. Chart payloads carry the owner as
    /// a full <c>artist</c> object; detail payloads may use <c>uploader</c>.
    /// Unknown shapes degrade to null per field.
    /// </summary>
    public static AudiomackPlaylistCandidate? FromJson(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var title = GetStringOrNull(element, "title") ?? GetStringOrNull(element, "name");
        var id = GetNumberOrStringOrNull(element, "id");
        if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        string? artistName = null;
        string? artistSlug = null;
        foreach (var ownerProperty in new[] { "artist", "uploader" })
        {
            if (!element.TryGetProperty(ownerProperty, out var owner))
            {
                continue;
            }

            if (owner.ValueKind == JsonValueKind.Object)
            {
                artistName ??= GetStringOrNull(owner, "name");
                artistSlug ??= GetStringOrNull(owner, "url_slug");
            }
            else if (owner.ValueKind == JsonValueKind.String)
            {
                artistName ??= GetStringOrNull(element, ownerProperty);
            }
        }

        string? url = GetHttpUrlOrNull(element, "url") ?? GetHttpUrlOrNull(element, "full_url");
        if (url is null
            && element.TryGetProperty("links", out var links)
            && links.ValueKind == JsonValueKind.Object)
        {
            url = GetHttpUrlOrNull(links, "self");
        }

        return new AudiomackPlaylistCandidate(
            Id: id,
            Title: title,
            ArtistName: artistName,
            ArtistSlug: artistSlug,
            UrlSlug: GetStringOrNull(element, "url_slug"),
            Genre: GetNameOrStringOrNull(element, "genre"),
            Image: GetHttpUrlOrNull(element, "image") ?? GetHttpUrlOrNull(element, "artwork"),
            TrackCount: GetIntOrNull(element, "track_count"),
            Url: url);
    }

    private static string? GetStringOrNull(JsonElement element, string propertyName)
        => element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? string.IsNullOrWhiteSpace(value.GetString()) ? null : value.GetString()!.Trim()
            : null;

    private static string? GetNumberOrStringOrNull(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => string.IsNullOrWhiteSpace(value.GetString()) ? null : value.GetString()!.Trim(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
    }

    private static int? GetIntOrNull(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
        {
            return number;
        }

        return int.TryParse(value.GetString(), out var parsed) ? parsed : null;
    }

    private static string? GetNameOrStringOrNull(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.String)
        {
            return string.IsNullOrWhiteSpace(value.GetString()) ? null : value.GetString()!.Trim();
        }

        return value.ValueKind == JsonValueKind.Object
            ? GetStringOrNull(value, "name") ?? GetStringOrNull(value, "slug") ?? GetStringOrNull(value, "title")
            : null;
    }

    private static string? GetHttpUrlOrNull(JsonElement element, string propertyName)
    {
        var url = GetStringOrNull(element, propertyName);
        return url is not null && (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            ? url
            : null;
    }
}

/// <summary>
/// A full Audiomack collection (playlist or album) with its ordered tracks.
/// Track order is provider order and is preserved end to end.
/// </summary>
public sealed record AudiomackCollectionDetails(
    string Type,
    string? Id,
    string? Title,
    string? ArtistName,
    string? ArtistSlug,
    string? Slug,
    string? Genre,
    string? Image,
    string? Url,
    IReadOnlyList<AudiomackSongCandidate> Tracks)
{
    public string? CanonicalUrl => !string.IsNullOrWhiteSpace(Url)
        ? Url
        : !string.IsNullOrWhiteSpace(ArtistSlug) && !string.IsNullOrWhiteSpace(Slug)
            ? $"https://audiomack.com/{ArtistSlug}/{Type}/{Slug}"
            : null;
}

/// <summary>One Audiomack browse genre/category.</summary>
public sealed record AudiomackGenre(string Slug, string DisplayName);

/// <summary>The market-specific browse tiles and their typed hub collections.</summary>
public sealed record AudiomackHubTile(string Id, string Title, string Tag, string Image);
public sealed record AudiomackHubCollection(string Title, string Type, IReadOnlyList<AudiomackHubItem> Items);
public sealed record AudiomackHubItem(string Id, string Title, string Type, string Artist, string Image, string Url)
{
    /// <summary>Album title for song items, from <c>album_details</c> or the flat <c>album</c> field.</summary>
    public string? AlbumTitle { get; init; }

    /// <summary>Recording ISRC for song items, when the hub payload carries one.</summary>
    public string? Isrc { get; init; }

    /// <summary>Recording duration in milliseconds for song items, when carried.</summary>
    public int? DurationMs { get; init; }
}
public sealed record AudiomackHub(string Title, IReadOnlyList<AudiomackHubCollection> Collections);

/// <summary>
/// The genre slugs Audiomack's chart endpoints verifiably serve
/// (`{genre}/chart/(songs|playlists)/weekly`). Slugs that 404 there
/// (e.g. `hip-hop`, `reggae`) are deliberately absent: a category that cannot
/// load is worse than a shorter list that always works.
/// </summary>
public static class AudiomackGenreCatalog
{
    public static readonly IReadOnlyList<AudiomackGenre> All = new[]
    {
        new AudiomackGenre("afrobeats", "Afrobeats"),
        new AudiomackGenre("rap", "Rap"),
        new AudiomackGenre("amapiano", "Amapiano"),
        new AudiomackGenre("pop", "Pop"),
        new AudiomackGenre("electronic", "Electronic"),
        new AudiomackGenre("rnb", "R&B"),
        new AudiomackGenre("gospel", "Gospel"),
        new AudiomackGenre("dancehall", "Dancehall"),
        new AudiomackGenre("rock", "Rock"),
        new AudiomackGenre("country", "Country")
    };

    public static AudiomackGenre? Find(string? slug)
    {
        if (string.IsNullOrWhiteSpace(slug))
        {
            return null;
        }

        var normalized = slug.Trim().ToLowerInvariant();
        return All.FirstOrDefault(genre => string.Equals(genre.Slug, normalized, StringComparison.Ordinal));
    }
}
