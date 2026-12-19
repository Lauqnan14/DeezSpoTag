using DeezSpoTag.Services.Settings;
using DeezSpoTag.Services.Utils;

namespace DeezSpoTag.Web.Services;

public sealed class LoginApiServices
{
    public LoginApiServices(
        IConfiguration configuration,
        DeezSpoTagSettingsService settings,
        DeezerAuthUtils auth,
        AppleMusicAccountService appleMusicAccount,
        DeezerLoginCoordinator deezerLogin)
    {
        Configuration = configuration;
        Settings = settings;
        Auth = auth;
        AppleMusicAccount = appleMusicAccount;
        DeezerLogin = deezerLogin;
    }

    public IConfiguration Configuration { get; }

    public DeezSpoTagSettingsService Settings { get; }

    public DeezerAuthUtils Auth { get; }

    public AppleMusicAccountService AppleMusicAccount { get; }

    public DeezerLoginCoordinator DeezerLogin { get; }
}
