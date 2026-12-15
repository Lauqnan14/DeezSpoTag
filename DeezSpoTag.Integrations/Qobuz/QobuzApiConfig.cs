namespace DeezSpoTag.Integrations.Qobuz;

public sealed class QobuzApiConfig
{
    public string AppId { get; set; } = "712109809";
    /// <summary>
    /// Optional signed-search app secret. When set, the public search API requests are signed
    /// with this pair (app_id + request_ts + request_sig) instead of relying on the web bundle
    /// bootstrap; a 403 still invalidates the cached pair. Left empty, the pair is bootstrapped
    /// from open.qobuz.com's main.js and unsigned requests are the fallback when that fails.
    /// </summary>
    public string SearchAppSecret { get; set; } = string.Empty;
    public string ApiBase { get; set; } = "https://www.qobuz.com/api.json/0.2/";
    public string DefaultStore { get; set; } = "us-en";
    public int PageSize { get; set; } = 500;
    public string BaseUrl { get; set; } = "https://www.qobuz.com";
    public int CookieCacheMinutes { get; set; } = 60;
    public int CacheDurationMinutes { get; set; } = 60;
    public bool EnableHiResSearch { get; set; } = true;
    public List<string> PreferredStores { get; set; } = new() { "us-en" };
    public bool StrictMatchFallback { get; set; } = false;
}

public readonly record struct QobuzOfficialCredentials(
    string AppId,
    string AuthToken,
    string AppSecret);

public interface IQobuzCredentialProvider
{
    Task<QobuzOfficialCredentials> GetCredentialsAsync(CancellationToken cancellationToken);
}
