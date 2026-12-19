using DeezSpoTag.Services.Download.Apple;
using DeezSpoTag.Services.Download.Apple.Account;
using DeezSpoTag.Services.Download.Apple.FairPlay;
using DeezSpoTag.Services.Settings;

namespace DeezSpoTag.Web.Services;

/// <summary>
/// Apple Music sign-in status snapshot consumed by the login UI and download
/// readiness checks. Sign-in runs entirely in-process through the native
/// account client.
/// </summary>
public sealed record AppleMusicAccountStatusSnapshot(
    string Status,
    string Message,
    string? Email,
    bool NeedsTwoFactor,
    bool SessionReady)
{
    public static AppleMusicAccountStatusSnapshot Missing =>
        new("missing", "Apple Music is not signed in. Enter your Apple ID credentials to login.", null, false, false);
}

public sealed record AppleMusicAccountDiagnostics(
    string? Storefront,
    bool HasApiToken,
    bool HasMediaUserToken,
    string? Message);

public sealed record AppleMusicAccountActionResult(
    bool Success,
    string? Error);

/// <summary>
/// In-process native Apple Music sign-in service: Apple ID login, 2FA,
/// session persistence and token acquisition run through the native account
/// client.
/// </summary>
public sealed class AppleMusicAccountService : IHostedService, IDisposable, IAppleAccountStatusProvider
{
    private const string StatusStarting = "starting";
    private const string StatusWaiting = "waitingForTwoFactor";
    private const string StatusSuccess = "success";
    private const string StatusFailed = "failed";

    private readonly PlatformAuthService _platformAuthService;
    private readonly DeezSpoTagSettingsService _settingsService;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<AppleMusicAccountService> _logger;
    private readonly object _sync = new();

    private AppleMusicAccountStatusSnapshot _status = AppleMusicAccountStatusSnapshot.Missing;
    private string? _email;
    private bool _loginInProgress;
    private bool _awaitingTwoFactor;
    private TaskCompletionSource<string>? _twoFactorTcs;
    private CancellationTokenSource? _loginCts;
    private Task? _loginTask;

    public AppleMusicAccountService(
        PlatformAuthService platformAuthService,
        DeezSpoTagSettingsService settingsService,
        IHttpClientFactory httpClientFactory,
        ILogger<AppleMusicAccountService> logger)
    {
        _platformAuthService = platformAuthService;
        _settingsService = settingsService;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var state = await _platformAuthService.LoadAsync();
                lock (_sync)
                {
                    _email ??= state.AppleMusic?.Email;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Failed to bootstrap Apple Music auth state email.");
            }
        }, CancellationToken.None);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        CancelPendingLogin();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        CancelPendingLogin();
    }

    private void CancelPendingLogin()
    {
        TaskCompletionSource<string>? tcs;
        CancellationTokenSource? cts;
        lock (_sync)
        {
            tcs = _twoFactorTcs;
            cts = _loginCts;
        }

        tcs?.TrySetCanceled();
        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed; nothing to cancel.
        }
    }

    public AppleMusicAccountStatusSnapshot GetStatus()
    {
        lock (_sync)
        {
            if (_loginInProgress || _awaitingTwoFactor)
            {
                return _status;
            }

            if (AppleNativeAccountSessionLoader.HasNativeSession())
            {
                _status = new AppleMusicAccountStatusSnapshot(
                    StatusSuccess,
                    "Signed in to Apple Music.",
                    _email,
                    false,
                    true);
                return _status;
            }

            if (_status.Status == StatusFailed)
            {
                return _status;
            }

            return new AppleMusicAccountStatusSnapshot(
                "missing",
                "Apple Music is not signed in. Enter your Apple ID credentials to login.",
                _email,
                false,
                false);
        }
    }

    public AppleMusicAccountDiagnostics GetDiagnostics()
    {
        var session = AppleNativeAccountSessionLoader.TryLoadSession();
        var profile = AppleNativeAccountSessionLoader.TryLoadProfile();
        var ready = AppleNativeAccountSessionLoader.HasNativeSession();
        return new AppleMusicAccountDiagnostics(
            profile?.Storefront,
            !string.IsNullOrWhiteSpace(session?.ApiToken),
            session is not null && session.MediaUserToken.Length >= 50,
            ready ? "Native Apple account session is available." : "Native Apple account is not signed in.");
    }

    AppleAccountStatusSnapshot IAppleAccountStatusProvider.GetStatus()
    {
        var status = GetStatus();
        return new AppleAccountStatusSnapshot(
            status.Status,
            status.Message,
            status.NeedsTwoFactor,
            status.SessionReady);
    }

    public async Task<AppleMusicAccountStatusSnapshot> StartLoginAsync(string email, string password, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(password))
        {
            var failed = new AppleMusicAccountStatusSnapshot(
                StatusFailed, "Email and password are required.", email, false, false);
            lock (_sync)
            {
                _status = failed;
            }

            return failed;
        }

        lock (_sync)
        {
            if (_loginInProgress)
            {
                return _status;
            }

            _loginInProgress = true;
            _awaitingTwoFactor = false;
            _email = email.Trim();
            _twoFactorTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _loginCts = new CancellationTokenSource();
            _status = new AppleMusicAccountStatusSnapshot(
                StatusStarting, "Signing in with your Apple ID...", _email, false, false);
            _loginTask = Task.Run(() => LoginCoreAsync(email.Trim(), password));
        }

        try
        {
            var loginTask = _loginTask!;
            var completed = await Task.WhenAny(loginTask, Task.Delay(TimeSpan.FromSeconds(2), cancellationToken));
            _ = completed;
        }
        catch (OperationCanceledException)
        {
            // Caller gave up waiting; the background login continues.
        }

        return GetStatus();
    }

    private async Task LoginCoreAsync(string email, string password)
    {
        CancellationToken cancellationToken;
        lock (_sync)
        {
            cancellationToken = _loginCts?.Token ?? CancellationToken.None;
        }

        try
        {
            var stateDir = AppleNativeAccountSessionLoader.ResolveStateDir();
            Directory.CreateDirectory(stateDir);
            var devicePath = Path.Combine(stateDir, "device.json");
            var sessionPath = Path.Combine(stateDir, "session.json");
            var httpClient = _httpClientFactory.CreateClient("AppleNativeAccount");
            var numericStorefront = AppleAccountStorefront.ToNumericStorefront(
                _settingsService.LoadSettings().AppleMusic?.Storefront);

            AppleAccountStoreClient storeClient;
            AppleFairPlayDeviceIdentity identity;
            if (File.Exists(devicePath))
            {
                var profile = AppleAccountDeviceProfile.LoadProfile(devicePath);
                identity = new AppleFairPlayDeviceIdentity(
                    profile.AndroidId, profile.Guid, profile.DeviceId, "profile");
                storeClient = new AppleAccountStoreClient(httpClient, profile);
            }
            else
            {
                identity = AppleFairPlayIdentity.IdentityFromUsername(email);
                storeClient = AppleAccountStoreClient.CreateFirstBoot(httpClient, identity, numericStorefront);
            }

            storeClient.SetProvisioner(async (spim, _, _, provisionToken) =>
            {
                var provisioned = await AppleAccountDeviceProfile.ProvisionStoreFromChallengeAsync(
                    httpClient,
                    identity,
                    spim,
                    new AppleProvisionChallengeOptions { Storefront = numericStorefront },
                    provisionToken);
                provisioned.SaveProfile(devicePath);
                storeClient.AdoptProfile(provisioned);
                return provisioned;
            });

            var session = await storeClient.LoginAsync(
                email,
                password,
                null,
                async () =>
                {
                    TaskCompletionSource<string> tcs;
                    lock (_sync)
                    {
                        _awaitingTwoFactor = true;
                        _status = new AppleMusicAccountStatusSnapshot(
                            StatusWaiting,
                            "Enter the 2FA code sent to your trusted Apple device.",
                            _email,
                            true,
                            false);
                        tcs = _twoFactorTcs
                            ?? throw new InvalidOperationException("Apple sign-in is not waiting for a verification code.");
                    }

                    var code = await tcs.Task.WaitAsync(TimeSpan.FromMinutes(5), cancellationToken);
                    lock (_sync)
                    {
                        _awaitingTwoFactor = false;
                        _status = new AppleMusicAccountStatusSnapshot(
                            StatusStarting, "Verifying two-factor code...", _email, false, false);
                    }

                    return code;
                },
                cancellationToken);

            var profileNow = storeClient.Profile();
            profileNow?.SaveProfile(devicePath);
            session.SaveRunSession(sessionPath);
            AppleNativeAccountSessionLoader.InvalidateCachedClient();

            string? mediaToken = null;
            string? apiToken = null;
            if (profileNow is not null)
            {
                try
                {
                    var nativeClient = new AppleNativeAccountClient(httpClient, profileNow, session, stateDir);
                    var acquired = await nativeClient.MediaUserTokenAsync(
                        forceRefresh: false, CancellationToken.None);
                    mediaToken = acquired.Token;
                    apiToken = session.ApiToken.Length > 0 ? session.ApiToken : null;
                    session.SaveRunSession(sessionPath);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Apple sign-in succeeded but initial token acquisition failed; it will be retried on use.");
                }
            }

            lock (_sync)
            {
                _email = email;
                _status = new AppleMusicAccountStatusSnapshot(
                    StatusSuccess, "Signed in to Apple Music.", email, false, true);
            }

            await PersistAuthStateAsync(email, mediaToken, apiToken, sessionReady: true, DateTimeOffset.UtcNow);
        }
        catch (OperationCanceledException)
        {
            SetFailedStatus(email, "Apple sign-in was cancelled.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Apple Music native sign-in failed.");
            SetFailedStatus(email, SanitizeOneLine(ex.Message));
        }
        finally
        {
            lock (_sync)
            {
                _loginInProgress = false;
                _awaitingTwoFactor = false;
                _twoFactorTcs = null;
                _loginCts?.Dispose();
                _loginCts = null;
                _loginTask = null;
            }
        }
    }

    private void SetFailedStatus(string email, string message)
    {
        lock (_sync)
        {
            // Logout may have already cleared the state; do not resurrect a
            // failure status over the logged-out snapshot.
            if (!_loginInProgress)
            {
                return;
            }

            _status = new AppleMusicAccountStatusSnapshot(StatusFailed, message, email, false, false);
        }

    }

    public Task<AppleMusicAccountStatusSnapshot> SubmitTwoFactorAsync(string code, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return Task.FromResult(new AppleMusicAccountStatusSnapshot(
                StatusFailed, "Verification code is required.", _email, true, false));
        }

        string clean;
        try
        {
            clean = AppleAccountStoreClient.CleanTwoFactorCode(code);
        }
        catch (ArgumentException ex)
        {
            return Task.FromResult(new AppleMusicAccountStatusSnapshot(
                StatusFailed, ex.Message, _email, true, false));
        }

        TaskCompletionSource<string>? tcs;
        lock (_sync)
        {
            tcs = _twoFactorTcs;
        }

        if (tcs is null || tcs.Task.IsCompleted)
        {
            return Task.FromResult(new AppleMusicAccountStatusSnapshot(
                StatusFailed,
                "No Apple sign-in is waiting for a verification code.",
                _email,
                false,
                AppleNativeAccountSessionLoader.HasNativeSession()));
        }

        tcs.TrySetResult(clean);
        return Task.FromResult(GetStatus());
    }

    public async Task<AppleMusicAccountActionResult> LogoutAsync(CancellationToken cancellationToken)
    {
        var result = new AppleMusicAccountActionResult(true, null);
        CancelPendingLogin();
        try
        {
            var stateDir = AppleNativeAccountSessionLoader.ResolveStateDir();
            foreach (var fileName in new[] { "session.json", "store.json" })
            {
                var path = Path.Combine(stateDir, fileName);
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }

            AppleNativeAccountSessionLoader.InvalidateCachedClient();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to clear native Apple Music session.");
            result = new AppleMusicAccountActionResult(false, ex.Message);
        }

        lock (_sync)
        {
            _loginInProgress = false;
            _awaitingTwoFactor = false;
            _email = null;
            _status = new AppleMusicAccountStatusSnapshot(
                result.Success ? "missing" : StatusFailed,
                result.Success
                    ? "Apple Music session cleared. Enter your Apple ID credentials to login."
                    : result.Error ?? "Failed to clear Apple Music session.",
                null,
                false,
                false);
        }

        try
        {
            await _platformAuthService.UpdateAsync(state =>
            {
                state.AppleMusic ??= new AppleMusicAuth();
                state.AppleMusic.SessionReady = false;
                state.AppleMusic.Email = null;
                state.AppleMusic.MediaUserToken = null;
                state.AppleMusic.AuthorizationToken = null;
                state.AppleMusic.SessionLoggedInAt = null;
                return 0;
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to persist Apple Music logout state.");
        }

        return result;
    }

    private async Task PersistAuthStateAsync(
        string email, string? mediaToken, string? apiToken, bool sessionReady, DateTimeOffset? loggedInAt)
    {
        try
        {
            await _platformAuthService.UpdateAsync(state =>
            {
                state.AppleMusic ??= new AppleMusicAuth();
                if (!string.IsNullOrWhiteSpace(email))
                {
                    state.AppleMusic.Email = email;
                }

                state.AppleMusic.SessionReady = sessionReady;
                state.AppleMusic.SessionLoggedInAt = loggedInAt;
                if (sessionReady)
                {
                    if (!string.IsNullOrWhiteSpace(mediaToken))
                    {
                        state.AppleMusic.MediaUserToken = mediaToken;
                    }

                    if (!string.IsNullOrWhiteSpace(apiToken))
                    {
                        state.AppleMusic.AuthorizationToken = apiToken;
                    }
                }
                else
                {
                    state.AppleMusic.MediaUserToken = null;
                    state.AppleMusic.AuthorizationToken = null;
                }

                return 0;
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to persist Apple Music auth state.");
        }
    }

    private static string SanitizeOneLine(string message)
    {
        var cleaned = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return cleaned.Length > 300 ? cleaned[..300] : cleaned;
    }
}
