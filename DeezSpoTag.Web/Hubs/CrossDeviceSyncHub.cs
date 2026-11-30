using DeezSpoTag.Services.Security;
using DeezSpoTag.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;

namespace DeezSpoTag.Web.Hubs;

[Authorize]
public sealed class CrossDeviceSyncHub : Hub
{
    /// <summary>
    /// Group prefix for per-account Spotify home feed updates. The suffix is the exact cache key
    /// resolved by the feed controller, so a supplemental update can only reach the account that
    /// owns it. Clients never receive another account's payload, even transiently.
    /// </summary>
    public const string SpotifyHomeFeedGroupPrefix = "spotify-home-feed:";

    private readonly ISpotifyUserContextAccessor _userContext;
    private readonly SpotifyUserAuthStore _userAuthStore;
    private readonly PlatformAuthService _platformAuthService;

    public CrossDeviceSyncHub(
        ISpotifyUserContextAccessor userContext,
        SpotifyUserAuthStore userAuthStore,
        PlatformAuthService platformAuthService)
    {
        _userContext = userContext;
        _userAuthStore = userAuthStore;
        _platformAuthService = platformAuthService;
    }

    public override async Task OnConnectedAsync()
    {
        var cacheKey = await SpotifyHomeFeedCacheKey.ResolveAsync(
            "default", _userContext, _userAuthStore, _platformAuthService);
        await Groups.AddToGroupAsync(Context.ConnectionId, SpotifyHomeFeedGroupPrefix + cacheKey);
        await base.OnConnectedAsync();
    }
}
