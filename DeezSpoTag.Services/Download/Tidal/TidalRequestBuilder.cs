using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Services.Download.Shared;

namespace DeezSpoTag.Services.Download.Tidal;

public static class TidalRequestBuilder
{
    private const string EngineName = "tidal";

    public static TidalDownloadRequest BuildRequest(TidalQueueItem item, DeezSpoTagSettings settings)
    {
        var request = RequestBuilderCommon.CreateCommonRequest<TidalDownloadRequest>(item, settings);
        var preferredQuality = RequestBuilderCommon.ResolvePreferredQuality(
            item.Quality,
            settings.TidalQuality,
            "LOSSLESS");
        var preferredTier = TidalStereoQuality.Normalize(preferredQuality);
        request.Quality = preferredTier == TidalStereoQualityTier.Unknown
            ? preferredQuality
            : TidalStereoQuality.ToFallbackQuality(preferredTier);
        request.IsVideo = string.Equals(item.ContentType, DeezSpoTag.Services.Download.Shared.Models.DownloadContentTypes.Video, StringComparison.OrdinalIgnoreCase);
        request.VideoOutputRoot = settings.Video?.VideoDownloadLocation ?? string.Empty;
        request.VideoMaxResolution = settings.Video?.TidalVideoMaxResolution ?? 1080;
        if (request.ServiceUrl.StartsWith("tidal:track:", StringComparison.OrdinalIgnoreCase))
        {
            request.ServiceUrl = string.Empty;
        }

        // Fallback Search seed: the matrix-mapped identity supplies audio only; the
        // common fields keep the requested edition's metadata for tagging.
        if (item.HasFallbackSeedMappedAudioFor(EngineName))
        {
            request.TidalId = item.FallbackSeedMappedId;
            request.ServiceUrl = item.FallbackSeedMappedUrl;
        }

        return request;
    }
}

public sealed record TidalTrackUrlResolutionRequest(
    string? TidalIdOrUrl,
    string TrackTitle,
    string ArtistName,
    string AlbumName,
    string Isrc,
    int ExpectedDuration,
    string RequestedQuality);

public sealed class TidalDownloadRequest : EngineDownloadRequestBase
{
    public string Quality { get; set; } = "";
    public bool IsVideo { get; set; }
    public string VideoOutputRoot { get; set; } = "";
    public int VideoMaxResolution { get; set; } = 1080;
    public string ResolvedPublicProviderId { get; set; } = "";
}
