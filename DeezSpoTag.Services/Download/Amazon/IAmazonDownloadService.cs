namespace DeezSpoTag.Services.Download.Amazon;

public interface IAmazonDownloadService
{
    Task<DeezSpoTag.Services.Download.Shared.ZarzSessionStatus> GetPublicDownloadSessionStatusAsync(
        CancellationToken cancellationToken)
        => Task.FromResult(new DeezSpoTag.Services.Download.Shared.ZarzSessionStatus(
            false, "missing", null, DateTimeOffset.UtcNow));

    Task<bool> HasPublicDownloadSessionAsync(CancellationToken cancellationToken);
    Task<bool> PeekPublicDownloadSessionAsync(CancellationToken cancellationToken);
    Task<string?> BeginPublicDownloadVerificationAsync(
        CancellationToken cancellationToken,
        string? publicAppBaseUrl = null);
    Task CompletePublicDownloadVerificationAsync(string grant, CancellationToken cancellationToken);

    Task<string> DownloadAsync(
        AmazonDownloadRequest request,
        bool embedMaxQualityCover,
        DeezSpoTag.Core.Models.Settings.TagSettings? tagSettings,
        Func<double, double, Task>? progressCallback,
        CancellationToken cancellationToken);
}
