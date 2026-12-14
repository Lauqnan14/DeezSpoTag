using DeezSpoTag.Services.Download.Apple;
using DeezSpoTag.Services.Download.Apple.Account;
using DeezSpoTag.Services.Download.Apple.FairPlay;
using DeezSpoTag.Services.Settings;

namespace DeezSpoTag.Web.Services;

/// <summary>
/// Apple Music sign-in status snapshot consumed by the login UI and download
/// readiness checks. The type name is retained for compatibility; sign-in now
/// runs entirely in-process through the native account client.
/// </summary>
public sealed record AppleMusicWrapperStatusSnapshot(
    string Status,
    string Message,
    string? Email,
    bool NeedsTwoFactor,
    bool WrapperReady)
{
    public static AppleMusicWrapperStatusSnapshot Missing =>
        new("missing", "Apple Music is not signed in. Enter your Apple ID credentials to login.", null, false, false);
}

public sealed record AppleMusicWrapperDiagnostics(
    string? WrapperHost,
    bool PortsOpen,
    bool AcceptingLoginCommands,
    bool SharedControlReady,
    string? SharedControlDetails,
    bool AccountInfoReachable,
    bool HasDevToken,
    bool HasMusicToken,
    string? StorefrontId,
    string? Message);

public sealed record AppleMusicWrapperHelperResult(
    bool Success,
    int ExitCode,
    string? Output,
    string? Error,
    string? HelperPath);

public sealed record AppleMusicWrapperHealthResult(
    bool AcceptingLoginCommands,
    string? Message,
    string? Host,
    bool PortsOpen,
    bool AccountInfoReachable,
    bool HasDevToken,
    bool HasMusicToken,
    string? StorefrontId,
    bool SharedControlReady,
    string? SharedControlDetails,
    AppleMusicWrapperHelperResult HelperStatus);

/// <summary>
/// In-process native Apple Music sign-in service. Replaces the former
/// external wrapper container: Apple ID login, 2FA, session persistence, and
/// token acquisition run through the ported native account client while the
/// public status/login/logout contracts stay unchanged for the existing UI.
/// </summary>
public sealed class AppleMusicWrapperService : IHostedService, IDisposable, IAppleWrapperStatusProvider
{
    private const string StatusStarting = "starting";
    private const string StatusWaiting = "waitingForTwoFactor";
    private const string StatusSuccess = "success";
    private const string StatusFailed = "failed";

    private readonly IWebHostEnvironment _environment;
    private readonly PlatformAuthService _platformAuthService;
    private readonly DeezSpoTagSettingsService _settingsService;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<AppleMusicWrapperService> _logger;
    private readonly object _sync = new();
    private readonly List<string> _recentOutput = [];

    private AppleMusicWrapperStatusSnapshot _status = AppleMusicWrapperStatusSnapshot.Missing;
    private string? _email;
    private bool _loginInProgress;
    private bool _awaitingTwoFactor;
    private TaskCompletionSource<string>? _twoFactorTcs;
    private CancellationTokenSource? _loginCts;
    private Task? _loginTask;

    public AppleMusicWrapperService(
        IWebHostEnvironment environment,
        PlatformAuthService platformAuthService,
        DeezSpoTagSettingsService settingsService,
        IHttpClientFactory httpClientFactory,
        ILogger<AppleMusicWrapperService> logger)
    {
        _environment = environment;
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

    public AppleMusicWrapperStatusSnapshot GetStatus()
    {
        lock (_sync)
        {
            if (_loginInProgress || _awaitingTwoFactor)
            {
                return _status;
            }

            if (AppleNativeAccountSessionLoader.HasNativeSession())
            {
                _status = new AppleMusicWrapperStatusSnapshot(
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

            return new AppleMusicWrapperStatusSnapshot(
                "missing",
                "Apple Music is not signed in. Enter your Apple ID credentials to login.",
                _email,
                false,
                false);
        }
    }

    public IReadOnlyList<string> GetRecentOutput()
    {
        lock (_sync)
        {
            return _recentOutput.ToList();
        }
    }

    public AppleMusicWrapperDiagnostics? GetDiagnostics()
    {
        var session = AppleNativeAccountSessionLoader.TryLoadSession();
        var profile = AppleNativeAccountSessionLoader.TryLoadProfile();
        var ready = AppleNativeAccountSessionLoader.HasNativeSession();
        return new AppleMusicWrapperDiagnostics(
            null,
            true,
            true,
            true,
            "In-process native account client (no external wrapper).",
            ready,
            !string.IsNullOrWhiteSpace(session?.ApiToken),
            session is not null && session.MediaUserToken.Length >= 50,
            profile?.Storefront,
            ready ? "Native Apple account session is available." : "Native Apple account is not signed in.");
    }

    AppleWrapperStatusSnapshot IAppleWrapperStatusProvider.GetStatus()
    {
        var status = GetStatus();
        return new AppleWrapperStatusSnapshot(
            status.Status,
            status.Message,
            status.NeedsTwoFactor,
            status.WrapperReady);
    }

    public async Task<AppleMusicWrapperStatusSnapshot> StartLoginAsync(string email, string password, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(password))
        {
            var failed = new AppleMusicWrapperStatusSnapshot(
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
            _status = new AppleMusicWrapperStatusSnapshot(
                StatusStarting, "Signing in with your Apple ID...", _email, false, false);
            AddRecentLocked("Apple Music native sign-in started.");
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
                AddRecent("Provisioned native Apple device profile from sign-in challenge.");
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
                        _status = new AppleMusicWrapperStatusSnapshot(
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
                        _status = new AppleMusicWrapperStatusSnapshot(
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
                _status = new AppleMusicWrapperStatusSnapshot(
                    StatusSuccess, "Signed in to Apple Music.", email, false, true);
            }

            AddRecent("Apple Music native sign-in succeeded.");
            await PersistAuthStateAsync(email, mediaToken, apiToken, wrapperReady: true, DateTimeOffset.UtcNow);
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

            _status = new AppleMusicWrapperStatusSnapshot(StatusFailed, message, email, false, false);
        }

        AddRecent($"Apple Music sign-in failed: {message}");
    }

    public Task<AppleMusicWrapperStatusSnapshot> SubmitTwoFactorAsync(string code, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return Task.FromResult(new AppleMusicWrapperStatusSnapshot(
                StatusFailed, "Verification code is required.", _email, true, false));
        }

        string clean;
        try
        {
            clean = AppleAccountStoreClient.CleanTwoFactorCode(code);
        }
        catch (ArgumentException ex)
        {
            return Task.FromResult(new AppleMusicWrapperStatusSnapshot(
                StatusFailed, ex.Message, _email, true, false));
        }

        TaskCompletionSource<string>? tcs;
        lock (_sync)
        {
            tcs = _twoFactorTcs;
        }

        if (tcs is null || tcs.Task.IsCompleted)
        {
            return Task.FromResult(new AppleMusicWrapperStatusSnapshot(
                StatusFailed,
                "No Apple sign-in is waiting for a verification code.",
                _email,
                false,
                AppleNativeAccountSessionLoader.HasNativeSession()));
        }

        tcs.TrySetResult(clean);
        AddRecent("Submitted Apple two-factor code.");
        return Task.FromResult(GetStatus());
    }

    public async Task<AppleMusicWrapperHelperResult> LogoutExternalWrapperSessionAsync(CancellationToken cancellationToken)
    {
        var result = new AppleMusicWrapperHelperResult(true, 0, "Native Apple session cleared.", null, null);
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
            result = new AppleMusicWrapperHelperResult(false, -1, null, ex.Message, null);
        }

        lock (_sync)
        {
            _loginInProgress = false;
            _awaitingTwoFactor = false;
            _email = null;
            _status = new AppleMusicWrapperStatusSnapshot(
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
                state.AppleMusic.WrapperReady = false;
                state.AppleMusic.Email = null;
                state.AppleMusic.MediaUserToken = null;
                state.AppleMusic.AuthorizationToken = null;
                state.AppleMusic.WrapperLoggedInAt = null;
                return 0;
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to persist Apple Music logout state.");
        }

        AddRecent("Apple Music native session cleared.");
        return result;
    }

    public Task<AppleMusicWrapperHelperResult> GetExternalWrapperHelperStatusAsync(CancellationToken cancellationToken)
    {
        var ready = AppleNativeAccountSessionLoader.HasNativeSession();
        return Task.FromResult(new AppleMusicWrapperHelperResult(
            ready,
            0,
            ready
                ? "Native Apple account client is ready (in-process)."
                : "Native Apple account is not signed in.",
            null,
            null));
    }

    public Task<AppleMusicWrapperHelperResult> RunExternalWrapperHelperAsync(string[] args, CancellationToken cancellationToken)
        => Task.FromResult(new AppleMusicWrapperHelperResult(
            false,
            -1,
            null,
            "The external Apple wrapper helper is no longer used; sign-in runs in-process.",
            null));

    public async Task<AppleMusicWrapperHealthResult> CheckExternalWrapperHealthAsync(CancellationToken cancellationToken)
    {
        var helper = await GetExternalWrapperHelperStatusAsync(cancellationToken);
        var session = AppleNativeAccountSessionLoader.TryLoadSession();
        var profile = AppleNativeAccountSessionLoader.TryLoadProfile();
        var ready = AppleNativeAccountSessionLoader.HasNativeSession();
        return new AppleMusicWrapperHealthResult(
            true,
            ready ? "Native Apple account client ready." : "Native Apple account is not signed in.",
            null,
            true,
            ready,
            !string.IsNullOrWhiteSpace(session?.ApiToken),
            session is not null && session.MediaUserToken.Length >= 50,
            profile?.Storefront,
            true,
            "In-process native account client (no external wrapper).",
            helper);
    }

    /// <summary>External wrapper mode is retired; sign-in is in-process.</summary>
    public static bool IsExternalModeEnabled() => false;

    private async Task PersistAuthStateAsync(
        string email, string? mediaToken, string? apiToken, bool wrapperReady, DateTimeOffset? loggedInAt)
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

                state.AppleMusic.WrapperReady = wrapperReady;
                state.AppleMusic.WrapperLoggedInAt = loggedInAt;
                if (wrapperReady)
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

    private void AddRecent(string message)
    {
        lock (_sync)
        {
            AddRecentLocked(message);
        }
    }

    private void AddRecentLocked(string message)
    {
        _recentOutput.Add(SanitizeOneLine(message));
        while (_recentOutput.Count > 50)
        {
            _recentOutput.RemoveAt(0);
        }
    }

    private static string SanitizeOneLine(string message)
    {
        var cleaned = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return cleaned.Length > 300 ? cleaned[..300] : cleaned;
    }
}
