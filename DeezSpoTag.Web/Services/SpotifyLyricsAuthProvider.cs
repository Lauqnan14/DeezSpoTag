using DeezSpoTag.Services.Download.Utils;

namespace DeezSpoTag.Web.Services;

public sealed class SpotifyLyricsAuthProvider : ISpotifyLyricsAuthProvider
{
    private const string DefaultUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/136.0.0.0 Safari/537.36";

    private readonly SpotifyUserAuthStore _userAuthStore;
    private readonly PlatformAuthService _platformAuthService;
    private readonly ISpotifyUserContextAccessor _userContext;
    private readonly SpotifyBlobService _blobService;
    private readonly ILogger<SpotifyLyricsAuthProvider> _logger;

    public SpotifyLyricsAuthProvider(
        SpotifyUserAuthStore userAuthStore,
        PlatformAuthService platformAuthService,
        ISpotifyUserContextAccessor userContext,
        SpotifyBlobService blobService,
        ILogger<SpotifyLyricsAuthProvider> logger)
    {
        _userAuthStore = userAuthStore;
        _platformAuthService = platformAuthService;
        _userContext = userContext;
        _blobService = blobService;
        _logger = logger;
    }

    public async Task<SpotifyLyricsAuthToken?> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        var userId = _userContext.UserId;
        if (string.IsNullOrWhiteSpace(userId))
        {
            _logger.LogWarning("Spotify lyrics authentication has no active user context.");
            return null;
        }

        var state = await _userAuthStore.LoadAuthoritativeAsync(userId, _platformAuthService);
        var resolution = await ResolveTokenFromStateAsync(state, cancellationToken);
        return resolution.Token;
    }

    /// <summary>Which auth source produced (or was last attempted for) the lyrics token.</summary>
    internal sealed record SpotifyLyricsTokenResolution(SpotifyLyricsAuthToken? Token, string Source);

    /// <summary>
    /// Web-player token first; when that fails operationally (timeout, TLS, bad response),
    /// the configured librespot blob is attempted instead of giving up. The source name is
    /// returned so callers and diagnostics can tell which path served the token.
    /// </summary>
    private async Task<SpotifyLyricsTokenResolution> ResolveTokenFromStateAsync(
        SpotifyUserAuthState state,
        CancellationToken cancellationToken)
    {
        var account = SpotifyUserAuthStore.ResolveActiveAccount(state);
        if (account is null)
        {
            _logger.LogWarning("Spotify lyrics authentication has no active authenticated account.");
            return new SpotifyLyricsTokenResolution(null, "none");
        }

        if (!string.IsNullOrWhiteSpace(account.WebPlayerBlobPath))
        {
            var token = await _blobService.GetWebPlayerTokenInfoAsync(
                account.WebPlayerBlobPath,
                cancellationToken);
            if (!string.IsNullOrWhiteSpace(token?.AccessToken))
            {
                return new SpotifyLyricsTokenResolution(
                    new SpotifyLyricsAuthToken(token!.AccessToken!, token.Country, DefaultUserAgent),
                    "web-player");
            }

            // An operational web-player failure does not mean the account cannot
            // authenticate: the librespot blob remains a usable token source.
            _logger.LogWarning(
                "Spotify web-player token for account {Account} failed; falling back to the librespot blob.",
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(account.Name));
        }

        var librespotBlobPath = SpotifyUserAuthStore.ResolveActiveLibrespotBlobPath(state);
        if (string.IsNullOrWhiteSpace(librespotBlobPath))
        {
            _logger.LogWarning(
                "Spotify lyrics authentication account {Account} has no usable authenticated blob.",
                DeezSpoTag.Core.Security.LogSanitizer.OneLine(account.Name));
            return new SpotifyLyricsTokenResolution(null, "none");
        }

        var librespotToken = await _blobService.GetWebApiAccessTokenAsync(
            librespotBlobPath,
            allowRetries: false,
            cancellationToken);
        return string.IsNullOrWhiteSpace(librespotToken.AccessToken)
            ? new SpotifyLyricsTokenResolution(null, "librespot")
            : new SpotifyLyricsTokenResolution(
                new SpotifyLyricsAuthToken(
                    librespotToken.AccessToken!,
                    Market: null,
                    DefaultUserAgent),
                "librespot");
    }
}
