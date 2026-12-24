namespace DeezSpoTag.Services.Download.Amazon;

public interface IAmazonDownloadService
{
    Task<DeezSpoTag.Services.Download.Shared.SessionStatus> GetPublicDownloadSessionStatusAsync(
        CancellationToken cancellationToken)
        => Task.FromResult(new DeezSpoTag.Services.Download.Shared.SessionStatus(
            false, "missing", null, DateTimeOffset.UtcNow));

    Task<bool> HasPublicDownloadSessionAsync(CancellationToken cancellationToken);
    Task<bool> PeekPublicDownloadSessionAsync(CancellationToken cancellationToken);

    /// <summary>Background keep-alive for a verified stored session (see SessionClient.RefreshSessionIfDueAsync). Default no-op for hosts without a  client.</summary>
    Task<bool> RefreshPublicDownloadSessionIfDueAsync(CancellationToken cancellationToken)
        => Task.FromResult(false);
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
