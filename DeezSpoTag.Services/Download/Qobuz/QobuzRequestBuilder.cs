using DeezSpoTag.Core.Models.Settings;
using DeezSpoTag.Services.Download.Shared;

namespace DeezSpoTag.Services.Download.Qobuz;

public static class QobuzRequestBuilder
{
    private const string EngineName = "qobuz";

    public static QobuzDownloadRequest BuildRequest(QobuzQueueItem item, DeezSpoTagSettings settings)
    {
        var request = RequestBuilderCommon.CreateCommonRequest<QobuzDownloadRequest>(item, settings);
        request.Quality = RequestBuilderCommon.ResolvePreferredQuality(
            item.Quality,
            settings.QobuzQuality,
            "6");
        // Fallback Search seed: the matrix-mapped identity supplies audio only; the
        // common fields above keep the requested edition's metadata for tagging.
        if (item.HasFallbackSeedMappedAudioFor(EngineName))
        {
            request.QobuzId = item.FallbackSeedMappedId;
            request.ServiceUrl = item.FallbackSeedMappedUrl;
            request.TrackUrl = item.FallbackSeedMappedUrl;
        }
        else if (string.IsNullOrWhiteSpace(request.TrackUrl) && !string.IsNullOrWhiteSpace(request.QobuzId))
        {
            request.TrackUrl = $"https://play.qobuz.com/track/{Uri.EscapeDataString(request.QobuzId)}";
        }

        return request;
    }
}

public sealed class QobuzDownloadRequest : EngineDownloadRequestBase
{
    public string Quality { get; set; } = "";
    public string? TrackUrl { get; set; }
    public QobuzQualityResolution? ResolvedQuality { get; set; }
    public bool EmbedMaxQualityCover { get; set; }
    public Func<string, Task>? SelectedQualityCallback { get; set; }
    public TagSettings? TagSettings { get; set; }
    public Func<double, double, Task>? ProgressCallback { get; set; }
}
