using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Services.Download.Shared;

namespace DeezSpoTag.Services.Download.Amazon;

public static class AmazonRequestBuilder
{
    private const string EngineName = "amazon";

    public static AmazonDownloadRequest BuildRequest(AmazonQueueItem item, DeezSpoTagSettings settings)
    {
        var request = RequestBuilderCommon.CreateCommonRequest<AmazonDownloadRequest>(item, settings);
        request.Quality = string.IsNullOrWhiteSpace(item.Quality) ? "ULTRA_HD_FLAC" : item.Quality;
        // Fallback Search seed: the matrix-mapped identity supplies audio only; the
        // common fields keep the requested edition's metadata for tagging.
        if (item.HasFallbackSeedMappedAudioFor(EngineName))
        {
            request.AmazonId = item.FallbackSeedMappedId;
            request.ServiceUrl = item.FallbackSeedMappedUrl;
        }

        return request;
    }
}

public sealed class AmazonDownloadRequest : EngineDownloadRequestBase
{
    public string Quality { get; set; } = "ULTRA_HD_FLAC";
}
