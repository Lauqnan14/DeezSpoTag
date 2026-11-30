using System.Text.Json;
using System.Text.Json.Serialization;
using DeezSpoTag.Core.Models.Qobuz;

namespace DeezSpoTag.Integrations.Qobuz;

public sealed class QobuzSearchList<T>
{
    [JsonPropertyName("offset")]
    public int Offset { get; set; }

    [JsonPropertyName("limit")]
    public int Limit { get; set; }

    private int _total;

    [JsonPropertyName("total")]
    public int Total
    {
        get => _total;
        set
        {
            _total = value;
            TotalSpecified = true;
        }
    }

    /// <summary>True only when the native response actually supplied a total.</summary>
    [JsonIgnore]
    public bool TotalSpecified { get; private set; }

    private List<T> _items = new();

    [JsonPropertyName("items")]
    public List<T> Items
    {
        get => _items;
        set
        {
            _items = value;
            ItemsSpecified = true;
        }
    }

    /// <summary>True only when the native response actually carried an items array.</summary>
    [JsonIgnore]
    public bool ItemsSpecified { get; private set; }
}

public sealed class QobuzTrackSearchResponse
{
    [JsonPropertyName("tracks")]
    public QobuzSearchList<QobuzTrack>? Tracks { get; set; }
}

public sealed class QobuzAlbumSearchResponse
{
    [JsonPropertyName("albums")]
    public QobuzSearchList<QobuzAlbum>? Albums { get; set; }
}

public sealed class QobuzArtistSearchResponse
{
    [JsonPropertyName("artists")]
    public QobuzSearchList<QobuzArtist>? Artists { get; set; }
}

public sealed class QobuzCatalogSearchResponse
{
    [JsonPropertyName("albums")]
    public QobuzSearchList<QobuzAlbum>? Albums { get; set; }

    [JsonPropertyName("tracks")]
    public QobuzSearchList<QobuzTrack>? Tracks { get; set; }

    [JsonPropertyName("artists")]
    public QobuzSearchList<QobuzArtist>? Artists { get; set; }
}

public sealed class QobuzAutosuggestResponse
{
    [JsonPropertyName("query")]
    public string? Query { get; set; }

    [JsonPropertyName("artists")]
    public JsonElement Artists { get; set; }

    [JsonPropertyName("albums")]
    public JsonElement Albums { get; set; }

    [JsonPropertyName("tracks")]
    public JsonElement Tracks { get; set; }
}
